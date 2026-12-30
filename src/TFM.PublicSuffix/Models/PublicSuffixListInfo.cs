namespace TFM.PublicSuffix
{
    /// <summary>Where the list currently in use came from.</summary>
    public enum PublicSuffixListSource
    {
        /// <summary>The copy compiled into this assembly at build time.</summary>
        Embedded,

        /// <summary>A copy downloaded from <see cref="PublicSuffixOptions.SourceUrl"/> since start.</summary>
        Network
    }

    /// <summary>
    /// What list is answering lookups right now.
    /// </summary>
    /// <remarks>
    /// Exposed because the refresh is deliberately invisible - it runs on a background thread and its
    /// failures leave a working list in place - so without this there is no way for a health endpoint to
    /// report whether the answers are coming from a current list or a shipped one.
    /// </remarks>
    /// <param name="Source">Embedded or downloaded.</param>
    /// <param name="RuleCount">Rules held, of every kind.</param>
    public readonly record struct PublicSuffixListInfo(PublicSuffixListSource Source, int RuleCount)
    {
        /// <summary>
        /// When this copy of the list was published, or null if it does not say.
        /// </summary>
        /// <remarks>
        /// The measure of how stale the answers are, which <see cref="Source"/> is not: a list downloaded at
        /// start by a process that has run for a year is older than the one in a fresh release.
        /// </remarks>
        public DateTimeOffset? Published { get; init; }
    }
}
