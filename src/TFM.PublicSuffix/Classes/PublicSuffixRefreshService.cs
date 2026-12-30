using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TFM.PublicSuffix
{
    /// <summary>
    /// Keeps the list current in the background, without any request ever waiting on it.
    /// </summary>
    /// <remarks>
    /// The embedded list answers every lookup from the moment the process starts, so this service is pure
    /// upside: if it succeeds the answers get more current, and if it never succeeds nothing breaks. That is
    /// also why it is noisy in the log - a failure here has no visible symptom, so the log is the only place
    /// anyone can find out that the list in use is a shipped one.
    /// <para>
    /// A downloaded list is checked before it is trusted. A 200 response is not on its own evidence of a
    /// usable list: a captive portal, a proxy error page and a truncated transfer all arrive that way, and
    /// swapping one in would quietly reduce every host to itself.
    /// </para>
    /// <para>
    /// Nothing may escape <see cref="ExecuteAsync"/>. By default .NET stops the whole application when a
    /// background service throws, and no fault in an optional refresh is worth that.
    /// </para>
    /// </remarks>
    internal sealed class PublicSuffixRefreshService(
        IHttpClientFactory httpClientFactory,
        IOptions<PublicSuffixOptions> options,
        ILogger<PublicSuffixRefreshService> logger) : BackgroundService
    {
        internal const string HttpClientName = "TFM.PublicSuffix";

        /// <summary>The list is around 330 KB. The cap is for a response that is not the list at all.</summary>
        private const int MaxResponseBytes = 8 * 1024 * 1024;

        /// <summary>The longest wait <see cref="Task.Delay(TimeSpan)"/> accepts: about 49 days.</summary>
        private static readonly TimeSpan _maxDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

        private EntityTagHeaderValue? _etag;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            //Hand control straight back to the host. StartAsync awaits this method only as far as its first
            //yield, so anything before this line is time added to application start - which is exactly what
            //this service exists to avoid.
            await Task.Yield();

            try
            {
                //Parsing the embedded list here saves the first request from paying for it.
                var baselineCount = PublicSuffixList.Baseline.Count;

                var settings = options.Value;
                if (!settings.RefreshFromNetwork)
                {
                    logger.LogInformation(
                        "Public suffix list refresh is disabled; serving the embedded list of {RuleCount} rules.",
                        baselineCount);
                    return;
                }

                if (settings.Problem() is { } problem)
                {
                    logger.LogError(
                        "Public suffix list refresh is disabled because {Problem}. Serving the embedded list " +
                        "of {RuleCount} rules.",
                        problem, baselineCount);
                    return;
                }

                while (!stoppingToken.IsCancellationRequested)
                    await RunCycleAsync(settings, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug("Public suffix list refresh stopped at shutdown.");
            }
            catch (Exception ex)
            {
                //Options that will not bind land here, as they are first read above.
                logger.LogError(ex,
                    "Public suffix list refresh has stopped after an unexpected error. Lookups are not " +
                    "affected, but the list will not be updated until the application restarts.");
            }
        }

        /// <summary>
        /// One refresh cycle: try until it works or the retry window runs out, then wait for the next.
        /// </summary>
        private async Task RunCycleAsync(PublicSuffixOptions settings, CancellationToken stoppingToken)
        {
            var cycle = Stopwatch.StartNew();
            logger.LogInformation("Refreshing the public suffix list from {SourceUrl}.", settings.SourceUrl);

            var delay = Min(settings.InitialRetryInterval, settings.MaxRetryInterval);
            var attempt = 0;
            var refreshed = false;

            while (!stoppingToken.IsCancellationRequested && cycle.Elapsed < settings.MaxRetryWindow)
            {
                attempt++;
                if (await TryRefreshAsync(settings, attempt, delay, stoppingToken))
                {
                    refreshed = true;
                    break;
                }

                //Sleeping past the end of the window would only delay the message saying we gave up.
                if (delay >= settings.MaxRetryWindow - cycle.Elapsed)
                    break;

                await WaitAsync(delay, stoppingToken);
                delay = NextRetryInterval(delay, settings);
            }

            if (!refreshed && !stoppingToken.IsCancellationRequested)
            {
                var current = PublicSuffixList.ListInfo;
                logger.LogError(
                    "Gave up refreshing the public suffix list after {Hours} hours and {Attempts} attempts; " +
                    "still serving the {ListSource} list of {RuleCount} rules.",
                    Math.Round(cycle.Elapsed.TotalHours, 1), attempt, current.Source, current.RuleCount);
            }

            var remaining = settings.RefreshInterval - cycle.Elapsed;
            if (remaining > TimeSpan.Zero)
                await WaitAsync(Jitter(remaining), stoppingToken);
        }

        /// <summary>
        /// One attempt. Returns true when there is nothing more to do this cycle - the list was replaced, or
        /// the server said it has not changed.
        /// </summary>
        internal async Task<bool> TryRefreshAsync(PublicSuffixOptions settings, int attempt, TimeSpan nextRetry,
            CancellationToken cancellationToken)
        {
            logger.LogDebug("Fetching the public suffix list, attempt {Attempt}.", attempt);
            var started = Stopwatch.StartNew();

            try
            {
                using var client = httpClientFactory.CreateClient(HttpClientName);
                client.Timeout = settings.RequestTimeout;
                client.MaxResponseContentBufferSize = MaxResponseBytes;

                using var request = new HttpRequestMessage(HttpMethod.Get, settings.SourceUrl);
                if (_etag != null)
                    request.Headers.IfNoneMatch.Add(_etag); //whole, so a weak tag keeps its W/ prefix

                using var response = await client.SendAsync(request, cancellationToken);

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    logger.LogDebug("The public suffix list is unchanged since the last fetch.");
                    return true;
                }

                if (!response.IsSuccessStatusCode)
                {
                    logger.LogWarning(
                        "Fetching the public suffix list returned {StatusCode} on attempt {Attempt}; " +
                        "retrying in {NextRetryInterval}.",
                        (int)response.StatusCode, attempt, nextRetry);
                    return false;
                }

                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var candidate = PublicSuffixRules.Parse(reader);

                var baselineCount = PublicSuffixList.Baseline.Count;
                var rejection = Rejection(candidate, baselineCount, settings);
                if (rejection != null)
                {
                    logger.LogWarning(
                        "Discarded the downloaded public suffix list because {Reason}: {RuleCount} rules " +
                        "against {BaselineCount} in the embedded list. The existing list still stands.",
                        rejection, candidate.Count, baselineCount);
                    return false;
                }

                var previous = PublicSuffixList.ListInfo;
                PublicSuffixList.Replace(candidate);
                _etag = response.Headers.ETag;

                logger.LogInformation(
                    "Public suffix list refreshed in {ElapsedMs}ms: {RuleCount} rules, previously " +
                    "{PreviousRuleCount} from the {PreviousSource} list.",
                    started.ElapsedMilliseconds, candidate.Count, previous.RuleCount, previous.Source);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; //the host is stopping, which is not a failure to retry
            }
            catch (TaskCanceledException ex)
            {
                logger.LogWarning(ex,
                    "Fetching the public suffix list timed out after {TimeoutSeconds}s on attempt {Attempt}; " +
                    "retrying in {NextRetryInterval}.",
                    settings.RequestTimeout.TotalSeconds, attempt, nextRetry);
                return false;
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex,
                    "Fetching the public suffix list failed on attempt {Attempt}; retrying in {NextRetryInterval}.",
                    attempt, nextRetry);
                return false;
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex,
                    "Reading the public suffix list failed on attempt {Attempt}; retrying in {NextRetryInterval}.",
                    attempt, nextRetry);
                return false;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Refreshing the public suffix list failed unexpectedly on attempt {Attempt}; " +
                    "retrying in {NextRetryInterval}. The existing list still stands.",
                    attempt, nextRetry);
                return false;
            }
        }

        /// <summary>
        /// Why a downloaded list should not be believed, or null if it should.
        /// </summary>
        /// <remarks>
        /// The list only ever grows by a few rules at a time, so anything materially smaller than the copy
        /// shipped in this assembly is a truncated transfer or an intercepted response - both of which parse
        /// perfectly well into a list that would answer every lookup wrongly.
        /// </remarks>
        internal static string? Rejection(PublicSuffixRules candidate, int baselineCount, PublicSuffixOptions options)
        {
            if (!candidate.SawIcannSection)
                return "it carries no ICANN section marker";

            if (candidate.UnclosedSection is { } section)
                return $"it stops before the end of its {section} section";

            if (candidate.Count < options.MinimumRuleCount)
                return $"it holds fewer than the {options.MinimumRuleCount} rules any real list has";

            if (candidate.Count < baselineCount * options.MinimumRuleCountRatio)
                return $"it is under {options.MinimumRuleCountRatio:P0} of the size of the embedded list";

            return null;
        }

        /// <summary>Doubles the wait, stopping at the ceiling: 1, 2, 4, 8, 16, 32, 60, 60 minutes.</summary>
        internal static TimeSpan NextRetryInterval(TimeSpan current, PublicSuffixOptions options) =>
            current >= options.MaxRetryInterval - current ? options.MaxRetryInterval : current + current;

        /// <summary>Waits any length of time, in steps that <see cref="Task.Delay(TimeSpan)"/> accepts.</summary>
        private static async Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            for (; delay > _maxDelay; delay -= _maxDelay)
                await Task.Delay(_maxDelay, cancellationToken);
            await Task.Delay(delay, cancellationToken);
        }

        /// <summary>
        /// Trims up to 5% off the wait between cycles.
        /// </summary>
        /// <remarks>
        /// Applied to the daily wait and not to the retry ladder. Every instance of a scaled out app starts
        /// within seconds of its siblings, and without this they would queue up on publicsuffix.org at the
        /// same moment every day for as long as they run.
        /// </remarks>
        private static TimeSpan Jitter(TimeSpan interval) => interval * (1 - (Random.Shared.NextDouble() * 0.05));

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    }
}
