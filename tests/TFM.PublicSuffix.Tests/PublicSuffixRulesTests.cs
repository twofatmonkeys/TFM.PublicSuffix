using System.Globalization;
using System.Net;
using System.Text;

namespace TFM.PublicSuffix.Tests
{
    /// <summary>
    /// The parser, the matcher and what counts as a name, down to the cases the reference vectors miss.
    /// </summary>
    [Collection(PublicSuffixListCollection.Name)]
    public class PublicSuffixRulesTests
    {
        private static PublicSuffixRules Parse(string list) => PublicSuffixRules.Parse(new StringReader(list));

        private static string Resource(System.Reflection.Assembly assembly, string name)
        {
            using var stream = assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"{name} is missing from {assembly.GetName().Name}.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        private static string EmbeddedList() =>
            Resource(typeof(PublicSuffixList).Assembly, PublicSuffixList.ResourceName);

        #region The matcher against a plain reading of the specification

        /// <summary>
        /// The published algorithm written as plainly as possible: split the name, try every rule form at
        /// every length. Far too slow to ship, and simple enough to trust.
        /// </summary>
        private sealed class ReferenceMatcher
        {
            private readonly HashSet<string> _rules = new(StringComparer.Ordinal);

            internal ReferenceMatcher(string list)
            {
                var idn = new IdnMapping();
                foreach (var line in list.Split('\n', StringSplitOptions.TrimEntries))
                    if (line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal))
                    {
                        var prefix = line[0] == '!' ? "!" : line.StartsWith("*.", StringComparison.Ordinal) ? "*." : "";
                        _rules.Add(prefix + idn.GetAscii(line[prefix.Length..]));
                    }
            }

            internal int Count => _rules.Count;
            internal IEnumerable<string> Rules => _rules;

            internal int SuffixLabelCount(string name)
            {
                var labels = name.Split('.');
                var longest = 1;
                for (var i = 0; i < labels.Length; i++)
                {
                    var candidate = string.Join('.', labels[i..]);
                    if (_rules.Contains("!" + candidate))
                        return labels.Length - i - 1;
                    if (_rules.Contains(candidate) || _rules.Contains("*." + string.Join('.', labels[(i + 1)..])))
                        longest = Math.Max(longest, labels.Length - i);
                }
                return longest;
            }
        }

        [Fact]
        public void EveryRuleInTheEmbeddedListMatchesAsTheSpecificationSays()
        {
            var list = EmbeddedList();
            var reference = new ReferenceMatcher(list);
            var rules = Parse(list);

            Assert.Equal(reference.Count, rules.Count);

            foreach (var rule in reference.Rules)
            {
                var name = rule.TrimStart('!', '*', '.');
                foreach (var host in new[] { name, "a." + name, "b.a." + name, "c.b.a." + name, "x" + name })
                {
                    var expected = reference.SuffixLabelCount(host);
                    var actual = rules.SuffixLabelCount(host);
                    Assert.True(expected == actual, $"{host}: expected {expected} labels, got {actual}");
                }
            }
        }

        [Fact]
        public void ANameWithManyLabelsCostsNoMoreThanAShortOne()
        {
            //The host is attacker controlled. Joining a candidate per label made this quadratic: a host of
            //this size used to allocate gigabytes.
            var host = string.Concat(Enumerable.Repeat("a.", 16_000)) + "example.com";
            PublicSuffixList.GetRegistrableDomain(host);

            var before = GC.GetAllocatedBytesForCurrentThread();
            var domain = PublicSuffixList.GetRegistrableDomain(host);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal("example.com", domain);
            Assert.InRange(allocated, 0, 1024);
        }

        [Fact]
        public void ARuleCanBePlainAndAWildcardParentAtOnce()
        {
            var rules = Parse("com\nfoo.com\n*.foo.com\n!bar.foo.com\n");

            Assert.Equal(4, rules.Count);
            Assert.Equal(2, rules.SuffixLabelCount("foo.com"));
            Assert.Equal(3, rules.SuffixLabelCount("x.foo.com"));
            Assert.Equal(3, rules.SuffixLabelCount("y.x.foo.com"));
            Assert.Equal(2, rules.SuffixLabelCount("bar.foo.com"));
        }

        [Fact]
        public void AnEmptyListFallsBackToTheDefaultRule()
        {
            var rules = Parse("");

            Assert.Equal(0, rules.Count);
            Assert.Equal(1, rules.SuffixLabelCount("example.com"));
        }

        #endregion

        #region Whether the whole list arrived

        [Fact]
        public void TheEmbeddedListIsComplete()
        {
            var rules = Parse(EmbeddedList());

            Assert.True(rules.SawIcannSection);
            Assert.Null(rules.UnclosedSection);
        }

        [Fact]
        public void AListCutShortIsRejectedEvenWhenItIsNearlyWhole()
        {
            //Ninety percent of the list passes any sensible size check, yet is missing private suffixes,
            //and a cookie on one of those would be shared between strangers.
            var list = EmbeddedList();
            var cut = Parse(list[..(list.Length * 9 / 10)]);

            Assert.Equal("PRIVATE DOMAINS", cut.UnclosedSection);
            Assert.Contains("stops before the end", PublicSuffixRefreshService.Rejection(
                cut, PublicSuffixList.Baseline.Count, new PublicSuffixOptions()));
        }

        [Fact]
        public void ASectionThatStartsInsideAnotherLeavesTheFirstUnclosed()
        {
            var rules = Parse("// ===BEGIN ICANN DOMAINS===\ncom\n// ===BEGIN PRIVATE DOMAINS===\nfoo.com\n" +
                              "// ===END PRIVATE DOMAINS===\n");

            Assert.Equal("ICANN DOMAINS", rules.UnclosedSection);
        }

        #endregion

        #region When the list was published

        [Fact]
        public void ThePublicationDateIsReadFromTheHeader()
        {
            var rules = Parse("// VERSION: 2026-08-19_19-18-48_UTC\ncom\n");

            Assert.Equal(new DateTimeOffset(2026, 8, 19, 19, 18, 48, TimeSpan.Zero), rules.Published);
        }

        [Theory]
        [InlineData("com\n")]
        [InlineData("// VERSION: yesterday\ncom\n")]
        [InlineData("// VERSION:\ncom\n")]
        public void AListWithoutAUsableDateHasNone(string list) => Assert.Null(Parse(list).Published);

        [Fact]
        public void TheReadmeNamesTheListThatIsEmbedded()
        {
            //dotnet build src/TFM.PublicSuffix -p:RefreshPublicSuffixList=true updates both together.
            var commit = EmbeddedList().Split('\n').Single(x => x.StartsWith("// COMMIT: ", StringComparison.Ordinal))
                ["// COMMIT: ".Length..].Trim();
            var published = Parse(EmbeddedList()).Published!.Value;
            var readme = Resource(typeof(PublicSuffixRulesTests).Assembly, "TFM.PublicSuffix.Tests.README.md");

            Assert.Contains(string.Create(CultureInfo.InvariantCulture,
                $"Embedded Public Suffix List: last updated {published:d MMMM yyyy}, commit [`{commit[..7]}`]" +
                $"(https://github.com/publicsuffix/list/commit/{commit})"), readme);
        }

        #endregion

        #region What counts as a name

        [Theory]
        [InlineData("256.1.1.1")]
        [InlineData("1.2.3.4.5")]
        [InlineData("example.123")]
        [InlineData("example.0x1f")]
        [InlineData("example.0x")]
        [InlineData("0x7f000001")]
        [InlineData("192.168.1.1.")]
        [InlineData("１９２.１６８.１.１")]
        public void AHostEndingInANumberIsNotAName(string host)
        {
            //256.1.1.1 does not parse as an address, and used to come back as the domain "1.1".
            Assert.Null(PublicSuffixList.GetRegistrableDomain(host));
            Assert.Null(PublicSuffixList.GetPublicSuffix(host));
            Assert.False(PublicSuffixList.IsPublicSuffix(host));
        }

        [Theory]
        [InlineData("1.example.com", "example.com")]
        [InlineData("123.com", "123.com")]
        [InlineData("a.0xyz", "a.0xyz")]
        [InlineData("a.1a", "a.1a")]
        public void ANumberElsewhereInTheHostIsFine(string host, string expected) =>
            Assert.Equal(expected, PublicSuffixList.GetRegistrableDomain(host));

        [Fact]
        public void TheAddressTestCoversEverythingTheFrameworkParses()
        {
            foreach (var host in new[] { "1", "127.1", "0x7f.1", "017700000001", "10.0.0.1", "255.255.255.255" })
            {
                Assert.True(IPAddress.TryParse(host, out _), host);
                Assert.Null(PublicSuffixList.GetRegistrableDomain(host));
            }
        }

        [Theory]
        [InlineData("www.食狮。com", "食狮.com")]
        [InlineData("www．食狮．com", "食狮.com")]
        [InlineData("www｡食狮｡com｡", "食狮.com")]
        [InlineData("www.example。co。uk", "example.co.uk")]
        public void AUnicodeFullStopSeparatesLabelsToo(string host, string expected) =>
            Assert.Equal(expected, PublicSuffixList.GetRegistrableDomain(host));

        [Theory]
        [InlineData("。")]
        [InlineData("a。。com")]
        [InlineData("。com")]
        [InlineData(".")]
        [InlineData("..")]
        public void AnEmptyLabelIsNotANameHoweverItIsWritten(string host) =>
            Assert.Null(PublicSuffixList.GetRegistrableDomain(host));

        [Theory]
        [InlineData("localhost.", "localhost")]
        [InlineData("192.168.1.1.", "192.168.1.1")]
        [InlineData("CO.UK.", "co.uk")]
        [InlineData(null, "")]
        [InlineData("", "")]
        public void TheCookieFallbackIsTidiedLikeAnyOtherAnswer(string? host, string expected) =>
            Assert.Equal(expected, PublicSuffixList.GetCookieDomain(host));

        [Theory]
        [InlineData("www.example.com", "com")]
        [InlineData("shop.example.co.uk", "co.uk")]
        [InlineData("co.uk", "co.uk")]
        [InlineData("a.b.ck", "b.ck")]
        [InlineData("www.ck", "ck")]
        [InlineData("localhost", "localhost")]
        [InlineData("192.168.1.1", null)]
        public void ThePublicSuffixIsThePartNobodyCanRegister(string host, string? expected) =>
            Assert.Equal(expected, PublicSuffixList.GetPublicSuffix(host));

        [Fact]
        public void AHostThatIsAlreadyTheAnswerIsReturnedAsIs()
        {
            const string host = "example.com";
            Assert.Same(host, PublicSuffixList.GetCookieDomain(host));
        }

        #endregion
    }
}
