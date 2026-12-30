using System;
using System.IO;
using System.Text;
using System.Threading;

namespace TFM.PublicSuffix
{
    /// <summary>
    /// Answers the one question the tracking packages ask of the Public Suffix List: given a request host,
    /// what is the widest domain a cookie can be scoped to?
    /// </summary>
    /// <remarks>
    /// Static rather than an injected service, because that is how every caller already uses it and the
    /// alternative buys nothing: the list is process wide either way, and a lookup needs no per request
    /// state. <see cref="PublicSuffixRefreshService"/> swaps a newer list in through <see cref="Replace"/>;
    /// everything else here is a pure function of the host.
    /// <para>
    /// There is no per host cache. A lookup is one pass over the host and a few hash probes, so there is
    /// little for a cache to save - and a cache keyed on the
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
                    ? Describe(PublicSuffixListSource.Network, refreshed)
                    : Describe(PublicSuffixListSource.Embedded, _baseline.Value);

                static PublicSuffixListInfo Describe(PublicSuffixListSource source, PublicSuffixRules rules) =>
                    new(source, rules.Count) { Published = rules.Published };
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
            if (!Labels.TryNormalise(host, out var name, out var match))
                return null;

            return name[Labels.StartOfLast(name, Current.SuffixLabelCount(match))..];
        }

        /// <summary>
        /// The public suffix plus one label - the widest domain a cookie can be scoped to.
        /// </summary>
        /// <returns>
        /// Null when the host has no registrable part: an address, a bare TLD, a public suffix in its own
        /// right such as <c>co.uk</c>, or a single label such as <c>localhost</c>.
        /// </returns>
        public static string? GetRegistrableDomain(string? host)
        {
            if (!Labels.TryNormalise(host, out var name, out var match))
                return null;

            //No start means the host is the suffix, so there is no label left to register.
            var start = Labels.StartOfLast(name, Current.SuffixLabelCount(match) + 1);
            return start < 0 ? null : name[start..];
        }

        /// <summary>
        /// The registrable domain, falling back to the host itself where there is none.
        /// </summary>
        /// <remarks>
        /// The contract a cookie domain actually needs, and the one the provider packages each used to
        /// implement for themselves: <c>www.example.com</c> becomes <c>example.com</c> so the cookie is
        /// shared across subdomains, while <c>localhost</c> and a bare address are handed back as they
        /// are because there is nothing wider to scope to.
        /// <para>
        /// Pass the host without a port: <c>Request.Host.Host</c>, not <c>Request.Host.Value</c>. A host with
        /// a port is not a name, so it would be handed back port and all.
        /// </para>
        /// </remarks>
        public static string GetCookieDomain(string? host)
        {
            if (!Labels.TryNormalise(host, out var name, out var match))
                return host == null ? string.Empty : Labels.Tidy(host);

            var start = Labels.StartOfLast(name, Current.SuffixLabelCount(match) + 1);
            return start < 0 ? name : name[start..];
        }

        /// <summary>Whether the host is itself a public suffix, such as <c>com</c> or <c>co.uk</c>.</summary>
        /// <remarks>
        /// True for any single label that is a name, listed or not, <c>localhost</c> included: the list's own
        /// default rule makes an unknown top level domain a suffix.
        /// </remarks>
        public static bool IsPublicSuffix(string? host) =>
            Labels.TryNormalise(host, out var name, out var match) &&
            Labels.StartOfLast(name, Current.SuffixLabelCount(match)) == 0;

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
