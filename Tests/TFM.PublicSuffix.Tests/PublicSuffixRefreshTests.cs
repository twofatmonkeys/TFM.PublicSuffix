using System.Net;
using Microsoft.Extensions.Logging;
using TFM.PublicSuffix;

namespace TFM.PublicSuffix.Tests
{
    /// <summary>
    /// The refresher exists so a shipped list does not go stale, and it must never cost a request anything.
    /// These tests hold it to both halves of that, and to saying out loud when it fails - the failures have
    /// no other symptom.
    /// </summary>
    /// <remarks>
    /// The current list is process wide state, so every test that swaps one in restores the baseline
    /// afterwards. <see cref="IDisposable"/> rather than a try/finally in each: xunit builds a fresh
    /// instance per test and disposes it either way, including when the test fails.
    /// </remarks>
    [Collection(PublicSuffixListCollection.Name)]
    public class PublicSuffixRefreshTests : IDisposable
    {
        private readonly CapturingLogger<PublicSuffixRefreshService> _log = new();
        private readonly PublicSuffixOptions _options = RefreshTestHelpers.Options();

        public void Dispose() => PublicSuffixList.ResetToBaseline();

        private PublicSuffixRefreshService Service(HttpMessageHandler handler) =>
            RefreshTestHelpers.Service(handler, _options, _log);

        private Task<bool> Attempt(HttpMessageHandler handler) =>
            Service(handler).TryRefreshAsync(_options, attempt: 1, TimeSpan.FromMinutes(1), CancellationToken.None);

        #region What is accepted

        [Fact]
        public async Task AGoodListReplacesTheBaseline()
        {
            var handler = StubHttpMessageHandler.Returning(HttpStatusCode.OK,
                RefreshTestHelpers.PlausibleList(extraRules: 50));

            Assert.True(await Attempt(handler));
            Assert.Equal(PublicSuffixListSource.Network, PublicSuffixList.ListInfo.Source);

            //The swapped list is a small synthetic one, so a rule it does not carry must now be unknown.
            Assert.Equal("something.unknown", PublicSuffixList.GetRegistrableDomain("a.something.unknown"));
        }

        [Fact]
        public async Task NotModifiedIsTreatedAsSuccess()
        {
            //A 304 means the list we already have is current, so the cycle is done and nothing is swapped.
            var handler = StubHttpMessageHandler.Returning(HttpStatusCode.NotModified);

            Assert.True(await Attempt(handler));
            Assert.Equal(PublicSuffixListSource.Embedded, PublicSuffixList.ListInfo.Source);
        }

        [Fact]
        public async Task TheEtagIsSentBackOnTheNextFetch()
        {
            //Without this the full list is transferred every day for the life of the process.
            var handler = StubHttpMessageHandler.Returning(HttpStatusCode.OK,
                RefreshTestHelpers.PlausibleList(50), etag: "\"abc123\"");
            var service = Service(handler);

            await service.TryRefreshAsync(_options, 1, TimeSpan.Zero, CancellationToken.None);
            await service.TryRefreshAsync(_options, 2, TimeSpan.Zero, CancellationToken.None);

            Assert.False(handler.Requests[0].Headers.Contains("If-None-Match"));
            Assert.Equal("\"abc123\"", handler.Requests[1].Headers.GetValues("If-None-Match").Single());
        }

        #endregion

        #region What is rejected

        [Fact]
        public async Task ATruncatedListIsRejectedAndTheBaselineStands()
        {
            //The important one. A transfer cut short parses perfectly well into a short list that would
            //answer every lookup wrongly, and it arrives as a 200 like any other.
            _options.MinimumRuleCountRatio = 0.8;
            var handler = StubHttpMessageHandler.Returning(HttpStatusCode.OK,
                RefreshTestHelpers.PlausibleList(extraRules: 20));

            Assert.False(await Attempt(handler));
            Assert.Equal(PublicSuffixListSource.Embedded, PublicSuffixList.ListInfo.Source);
            Assert.Contains(_log.At(LogLevel.Warning), x => x.Message.Contains("Discarded"));
        }

        [Fact]
        public async Task AnErrorPageIsRejectedAndTheBaselineStands()
        {
            //A captive portal or a proxy error document returns 200 with a body that is not a list at all.
            var handler = StubHttpMessageHandler.Returning(HttpStatusCode.OK,
                "<html><body>Sign in to continue</body></html>");

            Assert.False(await Attempt(handler));
            Assert.Equal(PublicSuffixListSource.Embedded, PublicSuffixList.ListInfo.Source);
            Assert.Contains(_log.At(LogLevel.Warning), x => x.Message.Contains("ICANN section marker"));
        }

        [Fact]
        public async Task AListMissingTheIcannMarkerIsRejected()
        {
            var handler = StubHttpMessageHandler.Returning(HttpStatusCode.OK, "com\nco.uk\nnet\norg\n");

            Assert.False(await Attempt(handler));
            Assert.Equal(PublicSuffixListSource.Embedded, PublicSuffixList.ListInfo.Source);
        }

        [Theory]
        [InlineData(HttpStatusCode.InternalServerError)]
        [InlineData(HttpStatusCode.BadGateway)]
        [InlineData(HttpStatusCode.NotFound)]
        [InlineData(HttpStatusCode.TooManyRequests)]
        public async Task AnUnsuccessfulStatusIsAFailedAttempt(HttpStatusCode status)
        {
            Assert.False(await Attempt(StubHttpMessageHandler.Returning(status)));
            Assert.Equal(PublicSuffixListSource.Embedded, PublicSuffixList.ListInfo.Source);
        }

        [Fact]
        public async Task ATimeoutIsAFailedAttempt()
        {
            //HttpClient surfaces its own timeout as a cancellation, which must not be read as a shutdown.
            var handler = StubHttpMessageHandler.Throwing(new TaskCanceledException("timed out"));

            Assert.False(await Attempt(handler));
            Assert.Contains(_log.At(LogLevel.Warning), x => x.Message.Contains("timed out"));
        }

        [Fact]
        public async Task ANetworkFailureIsAFailedAttempt()
        {
            var handler = StubHttpMessageHandler.Throwing(new HttpRequestException("no such host"));

            Assert.False(await Attempt(handler));
            Assert.Equal(PublicSuffixListSource.Embedded, PublicSuffixList.ListInfo.Source);
        }

        [Fact]
        public async Task ShutdownIsNotMistakenForAFailure()
        {
            //A cancelled fetch must propagate, so the loop stops rather than logging an error and retrying
            //its way through the host's shutdown timeout.
            using var stopping = new CancellationTokenSource();
            await stopping.CancelAsync();
            var handler = StubHttpMessageHandler.Returning(HttpStatusCode.OK, RefreshTestHelpers.PlausibleList(50));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Service(handler).TryRefreshAsync(_options, 1, TimeSpan.Zero, stopping.Token));

            Assert.Empty(_log.At(LogLevel.Warning));
            Assert.Empty(_log.At(LogLevel.Error));
        }

        #endregion

        #region Logging

        [Fact]
        public async Task ASuccessfulRefreshSaysSo()
        {
            //Nothing else changes observably when the list is replaced, so this entry is the only way an
            //operator can tell a current list from a shipped one.
            var handler = StubHttpMessageHandler.Returning(HttpStatusCode.OK, RefreshTestHelpers.PlausibleList(50));

            await Attempt(handler);

            Assert.Contains(_log.At(LogLevel.Information), x => x.Message.Contains("refreshed"));
        }

        [Fact]
        public async Task EveryFailureIsLoggedWithItsCause()
        {
            await Attempt(StubHttpMessageHandler.Returning(HttpStatusCode.InternalServerError));
            await Attempt(StubHttpMessageHandler.Throwing(new HttpRequestException("no such host")));
            await Attempt(StubHttpMessageHandler.Returning(HttpStatusCode.OK, "not a list"));

            //A failure that logs nothing is undiagnosable: the embedded list keeps serving, so there is no
            //other sign anything went wrong.
            Assert.Equal(3, _log.At(LogLevel.Warning).Count());
            Assert.Contains(_log.At(LogLevel.Warning), x => x.Exception is HttpRequestException);
        }

        [Fact]
        public async Task ARefreshDisabledByConfigurationSaysSoOnce()
        {
            //Otherwise a host that never sees an outbound request has no way to tell whether the refresh is
            //off or simply broken.
            _options.RefreshFromNetwork = false;
            var service = Service(StubHttpMessageHandler.Returning(HttpStatusCode.OK));

            await service.StartAsync(CancellationToken.None);
            await service.StopAsync(CancellationToken.None);

            Assert.Contains(_log.At(LogLevel.Information), x => x.Message.Contains("disabled"));
        }

        #endregion

        #region The retry ladder

        [Theory]
        [InlineData(1, 2)]
        [InlineData(2, 4)]
        [InlineData(4, 8)]
        [InlineData(8, 16)]
        [InlineData(16, 32)]
        [InlineData(32, 60)]
        [InlineData(60, 60)]
        public void TheRetryIntervalDoublesAndStopsAtAnHour(int current, int expected)
        {
            var options = new PublicSuffixOptions();

            Assert.Equal(TimeSpan.FromMinutes(expected),
                PublicSuffixRefreshService.NextRetryInterval(TimeSpan.FromMinutes(current), options));
        }

        [Fact]
        public void TheLadderReachesItsCeilingInSevenAttempts()
        {
            //Worth stating as a whole rather than only step by step: this is the shape of the first hour
            //of an outage, and the point past which the retry rate is constant.
            var options = new PublicSuffixOptions();
            var interval = options.InitialRetryInterval;
            var ladder = new List<double> { interval.TotalMinutes };

            for (var i = 0; i < 6; i++)
            {
                interval = PublicSuffixRefreshService.NextRetryInterval(interval, options);
                ladder.Add(interval.TotalMinutes);
            }

            Assert.Equal([1, 2, 4, 8, 16, 32, 60], ladder);
        }

        #endregion

        #region Nothing waits on the refresh

        [Fact]
        public async Task LookupsAreServedWhileARefreshIsInFlight()
        {
            //The requirement the whole design turns on. A fetch that never completes must not stop, slow or
            //deadlock a lookup - the embedded list answers throughout.
            using var release = new SemaphoreSlim(0);
            var handler = StubHttpMessageHandler.Awaiting(release, HttpStatusCode.OK);

            var inFlight = Attempt(handler);

            Assert.Equal("example.com", PublicSuffixList.GetCookieDomain("www.example.com"));
            Assert.Equal("example.co.uk", PublicSuffixList.GetCookieDomain("shop.example.co.uk"));
            Assert.False(inFlight.IsCompleted);

            release.Release();
            await inFlight;
        }

        [Fact]
        public async Task StartingTheServiceDoesNotWaitOnTheFetch()
        {
            //StartAsync awaits ExecuteAsync only as far as its first yield. If that yield were ever removed
            //the whole fetch would run inside application start.
            using var release = new SemaphoreSlim(0);
            var handler = StubHttpMessageHandler.Awaiting(release, HttpStatusCode.OK);
            var service = Service(handler);

            var start = Task.Run(() => service.StartAsync(CancellationToken.None));
            var finished = await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(5)));

            Assert.Same(start, finished);

            release.Release();
            await service.StopAsync(CancellationToken.None);
        }

        #endregion
    }
}
