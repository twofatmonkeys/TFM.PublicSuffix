using System;

namespace TFM.PublicSuffix
{
    /// <summary>
    /// How, and whether, the embedded list is refreshed from publicsuffix.org.
    /// </summary>
    /// <remarks>
    /// The defaults are the shipped behaviour: fetch shortly after start, retry a failure on a doubling
    /// interval for up to a day, and come back for a fresh copy every day thereafter. Nothing here affects
    /// how quickly a lookup answers - the embedded list serves every request from the moment the process
    /// starts, and a refresh only ever replaces it wholesale.
    /// <para>
    /// A setting that cannot work, such as a zero interval, turns the refresh off and logs an error naming
    /// it. It never stops the application.
    /// </para>
    /// </remarks>
    public class PublicSuffixOptions
    {
        /// <summary>The configuration section these options are bound from.</summary>
        public const string SectionName = "TFM:PublicSuffix";

        /// <summary>
        /// Whether to refresh the list over the network at all.
        /// </summary>
        /// <remarks>
        /// On by default, because a list shipped with the package goes stale and a registry that adds a
        /// suffix does not wait for the next release. Turn it off for an air gapped host, or anywhere an
        /// unexplained outbound request is worse than a list a few months old - the embedded copy is a
        /// complete, working list either way.
        /// </remarks>
        public bool RefreshFromNetwork { get; set; } = true;

        /// <summary>Where the list is fetched from.</summary>
        /// <remarks>For a host that may only reach an internal mirror. Must be an absolute http or https URL.</remarks>
        public Uri SourceUrl { get; set; } = new("https://publicsuffix.org/list/public_suffix_list.dat");

        /// <summary>How long to wait between refresh cycles once one has finished.</summary>
        public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromHours(24);

        /// <summary>
        /// How long a cycle keeps retrying before giving up and waiting for the next one.
        /// </summary>
        /// <remarks>
        /// Equal to <see cref="RefreshInterval"/> by default, so a cycle that never succeeds rolls straight
        /// into the next rather than leaving a gap where nothing is being attempted.
        /// </remarks>
        public TimeSpan MaxRetryWindow { get; set; } = TimeSpan.FromHours(24);

        /// <summary>The wait after the first failed attempt. Doubles from here.</summary>
        public TimeSpan InitialRetryInterval { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>The ceiling the doubling retry interval stops at.</summary>
        /// <remarks>Without one, a source that recovered after a few hours would go unnoticed for many more.</remarks>
        public TimeSpan MaxRetryInterval { get; set; } = TimeSpan.FromMinutes(60);

        /// <summary>How long a single fetch may take before it counts as a failed attempt.</summary>
        public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The smallest rule count a downloaded list may have and still be believed.
        /// </summary>
        /// <remarks>
        /// A flat floor under the proportional check below, so that a baseline which was itself somehow
        /// tiny cannot drag the bar down with it.
        /// </remarks>
        public int MinimumRuleCount { get; set; } = 1000;

        /// <summary>
        /// The share of the embedded list's rule count a download must reach to be believed, as a fraction.
        /// </summary>
        /// <remarks>
        /// The list only ever grows by a few rules at a time, so a copy materially smaller than the one
        /// shipped is a truncated transfer or an intercepted response rather than a real revision.
        /// </remarks>
        public double MinimumRuleCountRatio { get; set; } = 0.8;

        /// <summary>Why these options cannot drive a refresh, or null if they can.</summary>
        internal string? Problem()
        {
            if (SourceUrl is not { IsAbsoluteUri: true } ||
                (SourceUrl.Scheme != Uri.UriSchemeHttp && SourceUrl.Scheme != Uri.UriSchemeHttps))
                return $"{nameof(SourceUrl)} is not an absolute http or https URL";

            //A zero interval would call the source in a tight loop.
            foreach (var (name, value) in new[]
                     {
                         (nameof(RefreshInterval), RefreshInterval),
                         (nameof(MaxRetryWindow), MaxRetryWindow),
                         (nameof(InitialRetryInterval), InitialRetryInterval),
                         (nameof(MaxRetryInterval), MaxRetryInterval)
                     })
                if (value <= TimeSpan.Zero)
                    return $"{name} is {value}, and must be greater than zero";

            //The limits HttpClient.Timeout enforces.
            if (RequestTimeout != Timeout.InfiniteTimeSpan &&
                (RequestTimeout <= TimeSpan.Zero || RequestTimeout > TimeSpan.FromMilliseconds(int.MaxValue)))
                return $"{nameof(RequestTimeout)} is {RequestTimeout}, which is out of range";

            return null;
        }
    }
}
