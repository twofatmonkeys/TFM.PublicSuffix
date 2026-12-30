using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TFM.PublicSuffix.Tests
{
    /// <summary>
    /// Returns whatever the test told it to, and records what it was asked for.
    /// </summary>
    /// <remarks>
    /// The responder is asynchronous rather than a plain function on purpose. A handler that blocks inside
    /// <c>SendAsync</c> blocks the caller too, which would make a test meant to prove a fetch runs in the
    /// background prove the opposite while still passing.
    /// </remarks>
    internal sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private readonly List<HttpRequestMessage> _requests = [];

        internal IReadOnlyList<HttpRequestMessage> Requests => _requests;

        internal static StubHttpMessageHandler Returning(HttpStatusCode status, string? body = null,
            string? etag = null)
        {
            return new StubHttpMessageHandler((_, _) =>
            {
                var response = new HttpResponseMessage(status);
                if (body != null)
                    response.Content = new StringContent(body, Encoding.UTF8, "text/plain");
                if (etag != null)
                    response.Headers.TryAddWithoutValidation("ETag", etag);
                return Task.FromResult(response);
            });
        }

        internal static StubHttpMessageHandler Throwing(Exception exception) =>
            new((_, _) => throw exception);

        /// <summary>Answers only once the test releases it, without ever blocking a thread.</summary>
        internal static StubHttpMessageHandler Awaiting(SemaphoreSlim release, HttpStatusCode status)
        {
            return new StubHttpMessageHandler(async (_, cancellationToken) =>
            {
                await release.WaitAsync(cancellationToken);
                return new HttpResponseMessage(status);
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            _requests.Add(request);
            cancellationToken.ThrowIfCancellationRequested();
            return respond(request, cancellationToken);
        }
    }

    /// <summary>Hands out one client over the stub handler, so no test touches the network.</summary>
    internal sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    internal sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    /// <summary>
    /// Captures what was logged. The refresher is silent by design otherwise, so several of these tests
    /// have nothing else to assert against.
    /// </summary>
    internal sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<LogEntry> _entries = [];

        internal IReadOnlyList<LogEntry> Entries => _entries;

        /// <summary>A copy, because the background service may still be logging.</summary>
        internal IEnumerable<LogEntry> At(LogLevel level)
        {
            lock (_entries)
                return _entries.Where(x => x.Level == level).ToList();
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
                _entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
        }
    }

    internal static class RefreshTestHelpers
    {
        /// <summary>A list large enough and marked well enough to be believed.</summary>
        internal static string PlausibleList(int extraRules)
        {
            var builder = new StringBuilder();
            builder.AppendLine("// ===BEGIN ICANN DOMAINS===");
            builder.AppendLine("com");
            builder.AppendLine("co.uk");
            builder.AppendLine("*.ck");
            builder.AppendLine("!www.ck");
            for (var i = 0; i < extraRules; i++)
                builder.AppendLine($"rule{i}.example");
            builder.AppendLine("// ===END ICANN DOMAINS===");
            return builder.ToString();
        }

        internal static PublicSuffixOptions Options() => new()
        {
            //A synthetic list is a fraction of the size of the embedded baseline it is measured against, so
            //the proportional check has to be relaxed for one to get through at all. The tests that care
            //about that check turn it back on.
            MinimumRuleCount = 10,
            MinimumRuleCountRatio = 0,
            RequestTimeout = TimeSpan.FromSeconds(5)
        };

        internal static PublicSuffixRefreshService Service(HttpMessageHandler handler,
            PublicSuffixOptions options, CapturingLogger<PublicSuffixRefreshService> logger) =>
            new(new StubHttpClientFactory(handler), new OptionsWrapper<PublicSuffixOptions>(options), logger);
    }
}
