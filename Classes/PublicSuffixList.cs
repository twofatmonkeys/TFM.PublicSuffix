using System;
using System.IO;
using System.Text;
using System.Threading;

namespace TFM.PublicSuffix
{
    /// <summary>
    /// Answers the one question the tracking packages ask of the Public Suffix List: given a request host,
    /// what is the narrowest domain a cookie can be scoped to?
    /// </summary>
    /// <remarks>
    /// Static rather than an injected service, because that is how every caller already uses it and the
    /// alternative buys nothing: the list is process wide either way, and a lookup needs no per request
    /// state. <see cref="PublicSuffixRefreshService"/> swaps a newer list in through <see cref="Replace"/>;
    /// everything else here is a pure function of the host.
    /// <para>
    /// There is no per host cache. A lookup is a handful of string joins and hash probes, which is cheaper
    /// than the concurrent dictionary that would have to guard a cache - and a cache keyed on the
    /// <c>Host</c> header grows without bound, because that header is attacker controlled until a host
    /// configures <c>AllowedHosts</c>.
    /// </para>
    /// </remarks>
    public static class PublicSuffixList
    {
        internal const string ResourceName = "TFM.PublicSuffix.public_suffix_list.dat";

        private static readonly Lazy<PublicSuffixRules> _baseline =
            new(LoadEmbedded, LazyThreadSafetyMode.ExecutionAndPublication);

        private static PublicSuffixRules? _refreshed;

        /// <summary>
        /// The read path: one volatile read and a null check, so a lookup never waits on the refresh and a
        /// refresh never waits on a lookup.
        /// </summary>
        private static PublicSuffixRules Current => Volatile.Read(ref _refreshed) ?? _baseline.Value;

        /// <inheritdoc cref="PublicSuffixListInfo"/>
        public static PublicSuffixListInfo ListInfo
        {
            get
            {
                var refreshed = Volatile.Read(ref _refreshed);
                return refreshed != null
                    ? new PublicSuffixListInfo(PublicSuffixListSource.Network, refreshed.Count)
                    : new PublicSuffixListInfo(PublicSuffixListSource.Embedded, _baseline.Value.Count);
            }
        }

        /// <summary>
        /// The public suffix of the host - the part of it nobody can set a cookie on.
        /// </summary>
        /// <returns>
        /// Null when the host is not a domain name at all: blank, an IP address, or carrying an empty label
        /// such as the leading dot in <c>.example.com</c>.
        /// </returns>
        public static string? GetPublicSuffix(string? host)
        {
            if (!Labels.TrySplit(host, out var original, out var match))
                return null;

            var suffixLabels = SuffixLabelCount(Current, match);
            return string.Join('.', original, original.Length - suffixLabels, suffixLabels);
        }

        /// <summary>
        /// The public suffix plus one label - the narrowest domain a cookie can be scoped to.
        /// </summary>
        /// <returns>
        /// Null when the host has no registrable part: an address, a bare TLD, a public suffix in its own
        /// right such as <c>co.uk</c>, or a single label such as <c>localhost</c>.
        /// </returns>
        public static string? GetRegistrableDomain(string? host)
        {
            if (!Labels.TrySplit(host, out var original, out var match))
                return null;

            var suffixLabels = SuffixLabelCount(Current, match);
            if (original.Length <= suffixLabels)
                return null; //the host is the suffix, so there is no label left to register

            return string.Join('.', original, original.Length - suffixLabels - 1, suffixLabels + 1);
        }

        /// <summary>
        /// The registrable domain, falling back to the host itself where there is none.
        /// </summary>
        /// <remarks>
        /// The contract a cookie domain actually needs, and the one the provider packages each used to
        /// implement for themselves: <c>www.example.com</c> becomes <c>example.com</c> so the cookie is
        /// shared across subdomains, while <c>localhost</c> and a bare address are handed back untouched
        /// because there is nothing narrower to scope to.
        /// </remarks>
        public static string GetCookieDomain(string? host) =>
            GetRegistrableDomain(host) ?? host?.Trim().ToLowerInvariant() ?? string.Empty;

        /// <summary>Whether the host is itself a public suffix, such as <c>com</c> or <c>co.uk</c>.</summary>
        public static bool IsPublicSuffix(string? host)
        {
            if (!Labels.TrySplit(host, out var original, out var match))
                return false;

            return SuffixLabelCount(Current, match) == original.Length;
        }

        /// <summary>
        /// How many of the host's rightmost labels the prevailing rule covers.
        /// </summary>
        /// <remarks>
        /// The algorithm published at https://publicsuffix.org/list/, with one shortcut: candidates are
        /// tried longest first, so the first rule to match is already the one with the most labels and no
        /// separate "prevailing rule" comparison is needed. An exception rule is tested before a normal one
        /// at each length, because the specification has it win outright.
        /// <para>
        /// A host matching nothing falls to the implicit <c>*</c> rule, which is one label - so an unlisted
        /// TLD behaves like a listed one rather than swallowing the whole name.
        /// </para>
        /// </remarks>
        private static int SuffixLabelCount(PublicSuffixRules rules, string[] match)
        {
            for (var i = 0; i < match.Length; i++)
            {
                var candidate = string.Join('.', match, i, match.Length - i);

                //"!www.ck" says www.ck is registrable after all, so the suffix is what remains to its right.
                if (rules.IsException(candidate))
                    return match.Length - i - 1;

                if (rules.IsRule(candidate))
                    return match.Length - i;

                //"*.ck" is held as "ck": any single label above it is a suffix in its own right.
                if (i + 1 < match.Length &&
                    rules.IsWildcardParent(string.Join('.', match, i + 1, match.Length - i - 1)))
                    return match.Length - i;
            }

            return 1;
        }

        /// <summary>Swaps in a freshly downloaded list. One reference assignment, so no reader can tear.</summary>
        internal static void Replace(PublicSuffixRules rules) => Volatile.Write(ref _refreshed, rules);

        /// <summary>The list compiled into this assembly, which serves every lookup until a refresh lands.</summary>
        internal static PublicSuffixRules Baseline => _baseline.Value;

        /// <summary>
        /// Restores the embedded list. For tests, which must not leak a swapped list into the next one.
        /// </summary>
        internal static void ResetToBaseline() => Volatile.Write(ref _refreshed, null);

        private static PublicSuffixRules LoadEmbedded()
        {
            using var stream = typeof(PublicSuffixList).Assembly.GetManifestResourceStream(ResourceName)
                ?? throw new InvalidOperationException(
                    $"The embedded resource '{ResourceName}' is missing. It is declared in TFM.PublicSuffix.csproj; " +
                    "a build that drops it leaves every host resolving to itself, which looks like working code " +
                    "right up until a cookie fails to be shared across subdomains.");

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return PublicSuffixRules.Parse(reader);
        }
    }
}
