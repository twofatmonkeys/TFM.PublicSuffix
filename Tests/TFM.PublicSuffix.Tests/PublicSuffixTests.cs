using System.Reflection;
using System.Text;
using TFM.PublicSuffix;

namespace TFM.PublicSuffix.Tests
{
    /// <summary>
    /// The one decision four provider packages used to make for themselves, four slightly different ways.
    /// These tests pin down the single answer they now share.
    /// </summary>
    [Collection(PublicSuffixListCollection.Name)]
    public class PublicSuffixTests
    {
        #region The published reference vectors

        /// <summary>
        /// The test file published alongside the list itself, which every implementation is held to. It
        /// covers mixed case, leading dots, unlisted TLDs, wildcards, exceptions and IDN labels in both
        /// spellings - far more thoroughly than a hand written set would.
        /// </summary>
        public static TheoryData<string?, string?> ReferenceVectors()
        {
            var data = new TheoryData<string?, string?>();
            using var stream = typeof(PublicSuffixTests).Assembly
                .GetManifestResourceStream("TFM.PublicSuffix.Tests.tests.txt")
                ?? throw new InvalidOperationException("tests.txt is missing from the test assembly.");
            using var reader = new StreamReader(stream, Encoding.UTF8);

            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                    continue;

                var parts = line.Split(' ', 2, StringSplitOptions.TrimEntries);
                if (parts.Length != 2)
                    continue;

                data.Add(Literal(parts[0]), Literal(parts[1]));
            }

            return data;

            static string? Literal(string value) => value == "null" ? null : value;
        }

        [Theory]
        [MemberData(nameof(ReferenceVectors))]
        public void TheReferenceVectorsAllPass(string? host, string? expected)
        {
            Assert.Equal(expected, PublicSuffixList.GetRegistrableDomain(host));
        }

        [Fact]
        public void TheReferenceVectorsWereActuallyLoaded()
        {
            //A theory over an empty set reports a pass, so without this a missing resource would look
            //exactly like a clean run.
            Assert.InRange(ReferenceVectors().Count, 70, 500);
        }

        #endregion

        #region The cookie domain this family actually needs

        [Fact]
        public void ASubdomainResolvesToTheDomainACookieCanBeSetOn()
        {
            //The whole point: a cookie set on www.example.com is invisible to shop.example.com, so every
            //provider has to widen the host to the registrable domain before writing one.
            Assert.Equal("example.com", PublicSuffixList.GetCookieDomain("www.example.com"));
        }

        [Fact]
        public void AMultiLabelSuffixIsNotMistakenForADomain()
        {
            //Naively taking the last two labels would give "co.uk", which no browser will accept and which
            //would be a security hole in any browser that did.
            Assert.Equal("example.co.uk", PublicSuffixList.GetCookieDomain("shop.example.co.uk"));
        }

        [Fact]
        public void APrivateSuffixIsHonoured()
        {
            //Nobody can set a cookie on blogspot.com, so the private half of the list has to be loaded too.
            Assert.Equal("foo.blogspot.com", PublicSuffixList.GetCookieDomain("foo.blogspot.com"));
        }

        [Fact]
        public void LocalhostIsReturnedUnchanged()
        {
            //There is nothing narrower to scope to, and a development host that got null here would write
            //a cookie with no domain at all.
            Assert.Equal("localhost", PublicSuffixList.GetCookieDomain("localhost"));
            Assert.Null(PublicSuffixList.GetRegistrableDomain("localhost"));
        }

        [Theory]
        [InlineData("192.168.1.1")]
        [InlineData("203.0.113.7")]
        [InlineData("2001:db8::1")]
        [InlineData("[2001:db8::1]")]
        public void AnAddressIsReturnedUnchanged(string host)
        {
            //A cookie cannot be domain scoped to an address. Treating 192.168.1.1 as a name would hand back
            //"168.1.1", which is worse than useless.
            Assert.Null(PublicSuffixList.GetRegistrableDomain(host));
            Assert.Equal(host.ToLowerInvariant(), PublicSuffixList.GetCookieDomain(host));
        }

        [Theory]
        [InlineData("com")]
        [InlineData("co.uk")]
        [InlineData("blogspot.com")]
        public void APublicSuffixOnItsOwnHasNoRegistrableDomain(string host)
        {
            Assert.Null(PublicSuffixList.GetRegistrableDomain(host));
            Assert.True(PublicSuffixList.IsPublicSuffix(host));
        }

        [Fact]
        public void AnOrdinaryDomainIsNotAPublicSuffix()
        {
            Assert.False(PublicSuffixList.IsPublicSuffix("example.com"));
            Assert.False(PublicSuffixList.IsPublicSuffix("www.example.com"));
        }

        [Theory]
        [InlineData("WwW.Example.COM", "example.com")]
        [InlineData("  www.example.com  ", "example.com")]
        [InlineData("example.com.", "example.com")]
        public void AHostIsNormalisedBeforeItIsMatched(string host, string expected)
        {
            //Host headers arrive in whatever case and shape the client felt like sending.
            Assert.Equal(expected, PublicSuffixList.GetRegistrableDomain(host));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(".example.com")]
        [InlineData("example..com")]
        public void NothingIsReportedForWhatIsNotAName(string? host)
        {
            //A leading or doubled dot is malformed rather than something to tidy up: the reference vectors
            //require ".com" to resolve to nothing at all.
            Assert.Null(PublicSuffixList.GetRegistrableDomain(host));
        }

        [Fact]
        public void AUnicodeHostIsMatchedAsPunycodeAndAnsweredInTheFormItArrived()
        {
            //The rules are stored punycoded because that is the only form the two spellings compare equal
            //in, but a caller that passed unicode gets unicode back - a cookie domain has to match the host
            //it was derived from.
            Assert.Equal("食狮.com.cn", PublicSuffixList.GetRegistrableDomain("www.食狮.com.cn"));
            Assert.Equal("xn--85x722f.com.cn", PublicSuffixList.GetRegistrableDomain("www.xn--85x722f.com.cn"));
        }

        [Fact]
        public void TheProviderConventionOfALeadingDotStillWorks()
        {
            //Three of the provider packages write $".{domain}". RFC 6265 has the browser strip it, so this
            //is only here to record that the shared helper returns the bare form they prepend to.
            Assert.Equal("example.com", PublicSuffixList.GetCookieDomain("www.example.com"));
        }

        #endregion

        #region The embedded list

        [Fact]
        public void TheBaselineLoadsFromTheEmbeddedResource()
        {
            //A missing or truncated resource would leave every host resolving to itself, which looks like
            //working code right up until a cookie fails to be shared across subdomains.
            Assert.InRange(PublicSuffixList.Baseline.Count, 5000, 100_000);
        }

        [Fact]
        public void TheBaselineIsWhatAnswersUntilARefreshLands()
        {
            PublicSuffixList.ResetToBaseline();
            var info = PublicSuffixList.ListInfo;

            Assert.Equal(PublicSuffixListSource.Embedded, info.Source);
            Assert.Equal(PublicSuffixList.Baseline.Count, info.RuleCount);
        }

        [Fact]
        public void TheEmbeddedListCarriesBothHalvesOfTheFile()
        {
            //The ICANN marker is what the refresher checks a download against, so a baseline without it
            //would make every download look rejectable by comparison.
            Assert.True(PublicSuffixList.Baseline.SawIcannSection);
        }

        #endregion
    }
}
