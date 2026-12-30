using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;

namespace TFM.PublicSuffix
{
    /// <summary>
    /// One parsed copy of the Public Suffix List, immutable once built.
    /// </summary>
    /// <remarks>
    /// Immutability is what lets <see cref="PublicSuffixList"/> swap a freshly downloaded list in under a
    /// single reference assignment: a reader holding the old snapshot keeps a complete, coherent list
    /// rather than watching it mutate underneath, so the read path needs no lock at all.
    /// <para>
    /// Rules are stored punycoded and lower cased, because that is the only form in which a unicode host
    /// and its <c>xn--</c> spelling compare equal.
    /// </para>
    /// <para>
    /// The table is hand written for one reason: its hash runs from the last character to the first. One
    /// pass over a host therefore yields the hash of every suffix of it along the way, with no substring
    /// and no second read, on every target framework. docs/benchmarks.md has the measurements.
    /// </para>
    /// </remarks>
    internal sealed class PublicSuffixRules
    {
        [Flags]
        private enum RuleKinds
        {
            None = 0,

            /// <summary><c>com</c>, <c>co.uk</c>.</summary>
            Plain = 1,

            /// <summary>The parent of a wildcard rule, so <c>*.ck</c> is held as <c>ck</c>.</summary>
            WildcardParent = 2,

            /// <summary>The body of an exception rule, so <c>!www.ck</c> is held as <c>www.ck</c>.</summary>
            Exception = 4
        }

        private readonly record struct Entry(string Name, uint Hash, RuleKinds Kinds, int Next);

        private const uint HashSeed = 2166136261;

        /// <summary>The index of the first entry in each bucket, or -1. The length is a power of two.</summary>
        private readonly int[] _buckets;

        private readonly Entry[] _entries;

        /// <summary>The most labels any rule has, and so the furthest into a host worth reading.</summary>
        private readonly int _maxLabels;

        private PublicSuffixRules(Dictionary<string, RuleKinds> rules, bool sawIcannSection,
            string? unclosedSection, DateTimeOffset? published)
        {
            SawIcannSection = sawIcannSection;
            UnclosedSection = unclosedSection;
            Published = published;

            _entries = new Entry[rules.Count];
            _buckets = new int[BitOperations.RoundUpToPowerOf2((uint)rules.Count + 1)];
            Array.Fill(_buckets, -1);

            var index = 0;
            foreach (var (name, kinds) in rules)
            {
                var hash = HashSeed;
                var labels = 1;
                for (var i = name.Length - 1; i >= 0; i--)
                {
                    hash = AddToHash(hash, name[i]);
                    if (name[i] == '.')
                        labels++;
                }

                ref var bucket = ref _buckets[BucketOf(hash)];
                _entries[index] = new Entry(name, hash, kinds, bucket);
                bucket = index++;

                Count += BitOperations.PopCount((uint)kinds);
                _maxLabels = Math.Max(_maxLabels, labels);
            }
        }

        /// <summary>Every rule of every kind. A list that lost most of its rules is still a valid parse.</summary>
        internal int Count { get; }

        /// <summary>
        /// Whether the source carried the <c>===BEGIN ICANN DOMAINS===</c> marker. A proxy login page or an
        /// error document parses to a handful of junk rules without ever containing it.
        /// </summary>
        internal bool SawIcannSection { get; }

        /// <summary>
        /// A section that began and never ended, or null. The one sure sign that a transfer was cut short:
        /// what did arrive parses without complaint.
        /// </summary>
        internal string? UnclosedSection { get; }

        /// <summary>When the list was published, from its <c>VERSION</c> header, or null without one.</summary>
        internal DateTimeOffset? Published { get; }

        /// <summary>
        /// How many of a name's rightmost labels are its public suffix. Always at least one.
        /// </summary>
        /// <remarks>
        /// The algorithm published at https://publicsuffix.org/list/. Suffixes are tried shortest first, so
        /// a later match always has more labels than an earlier one and simply replaces it, while an
        /// exception rule wins outright. A name matching nothing falls to the implicit <c>*</c> rule, which
        /// is one label, so an unlisted TLD behaves like a listed one.
        /// <para>
        /// Reading stops at the deepest rule in the list. The host is attacker controlled, so the cost must
        /// not depend on how many labels it has.
        /// </para>
        /// </remarks>
        /// <param name="name">A name from <see cref="Labels.TryNormalise"/>, in its punycoded form.</param>
        internal int SuffixLabelCount(ReadOnlySpan<char> name)
        {
            var suffix = 1;
            var labels = 1;
            var hash = HashSeed;

            for (var i = name.Length - 1; ; i--)
            {
                if (i < 0 || name[i] == '.')
                {
                    var kinds = Find(name[(i + 1)..], hash);

                    //"!www.ck" says www.ck is registrable after all, so the suffix is what is to its right.
                    if ((kinds & RuleKinds.Exception) != 0)
                        return Math.Max(labels - 1, 1);

                    //"*.ck" makes any single label above "ck" a suffix in its own right.
                    if ((kinds & RuleKinds.WildcardParent) != 0 && i > 0)
                        suffix = labels + 1;
                    else if ((kinds & RuleKinds.Plain) != 0)
                        suffix = labels;

                    if (i < 0 || ++labels > _maxLabels)
                        return suffix;
                }

                hash = AddToHash(hash, name[i]);
            }
        }

        private RuleKinds Find(ReadOnlySpan<char> name, uint hash)
        {
            for (var i = _buckets[BucketOf(hash)]; i >= 0; i = _entries[i].Next)
            {
                ref readonly var entry = ref _entries[i];
                if (entry.Hash == hash && name.SequenceEqual(entry.Name))
                    return entry.Kinds;
            }
            return RuleKinds.None;
        }

        /// <summary>
        /// FNV-1a. Its weakness against chosen keys does not matter: only the list's own rules are ever
        /// stored, so a hostile host can probe a bucket but never fill one.
        /// </summary>
        private static uint AddToHash(uint hash, char c) => (hash ^ c) * 16777619;

        private int BucketOf(uint hash) => (int)((hash ^ (hash >> 15)) & (uint)(_buckets.Length - 1));

        /// <summary>
        /// Reads the list format: comments start with <c>//</c>, blank lines are ignored, and a rule is the
        /// first whitespace delimited token on its line.
        /// </summary>
        /// <remarks>
        /// Both the ICANN and PRIVATE sections are kept. Dropping the private half would be wrong for the
        /// job this library exists to do - nobody can set a cookie on <c>blogspot.com</c>, so
        /// <c>foo.blogspot.com</c> has to be its own registrable domain.
        /// <para>
        /// A rule that will not convert to punycode is skipped rather than failing the whole list: one
        /// malformed line upstream should cost that line, not every lookup the process makes.
        /// </para>
        /// </remarks>
        internal static PublicSuffixRules Parse(TextReader reader)
        {
            ArgumentNullException.ThrowIfNull(reader);

            var rules = new Dictionary<string, RuleKinds>(StringComparer.Ordinal);
            var sawIcannSection = false;
            string? openSection = null;
            string? unclosedSection = null;
            DateTimeOffset? published = null;

            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0)
                    continue;

                if (line.StartsWith("//", StringComparison.Ordinal))
                {
                    if (Between(line, "===BEGIN ", "===") is { } begun)
                    {
                        unclosedSection ??= openSection;
                        openSection = begun;
                        sawIcannSection |= begun == "ICANN DOMAINS";
                    }
                    else if (openSection != null && Between(line, "===END ", "===") == openSection)
                        openSection = null;
                    else if (published == null && line.StartsWith("// VERSION:", StringComparison.Ordinal))
                        published = ParseVersion(line["// VERSION:".Length..]);
                    continue;
                }

                //The format allows trailing commentary after the rule itself.
                var space = line.AsSpan().IndexOfAny(' ', '\t');
                var rule = space < 0 ? line : line[..space];

                var kind = RuleKinds.Plain;
                if (rule[0] == '!')
                {
                    rule = rule[1..];
                    kind = RuleKinds.Exception;
                }
                else if (rule.StartsWith("*.", StringComparison.Ordinal))
                {
                    //Stored as the parent: "*.ck" is a statement about anything one label below "ck".
                    rule = rule[2..];
                    kind = RuleKinds.WildcardParent;
                }

                if (Labels.TryNormalise(rule, out _, out var name))
                    rules[name] = rules.GetValueOrDefault(name) | kind;
            }

            return new PublicSuffixRules(rules, sawIcannSection, unclosedSection ?? openSection, published);
        }

        /// <summary>What sits between two markers, or null when either is missing.</summary>
        private static string? Between(string line, string before, string after)
        {
            var start = line.IndexOf(before, StringComparison.Ordinal);
            if (start < 0)
                return null;
            start += before.Length;
            var end = line.IndexOf(after, start, StringComparison.Ordinal);
            return end < 0 ? null : line[start..end];
        }

        /// <summary>Reads <c>2026-08-19_19-18-48_UTC</c>. Null for anything else: it is only a label.</summary>
        private static DateTimeOffset? ParseVersion(string value) =>
            DateTimeOffset.TryParseExact(value.Trim(), "yyyy-MM-dd'_'HH-mm-ss'_UTC'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var published) ? published : null;
    }
}
