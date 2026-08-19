using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace TFM.PublicSuffix
{
    /// <summary>
    /// One parsed copy of the Public Suffix List, immutable once built.
    /// </summary>
    /// <remarks>
    /// Immutability is what lets <see cref="PublicSuffixList"/> swap a freshly downloaded list in under a
    /// single reference assignment: a reader holding the old snapshot keeps a complete, coherent list
    /// rather than watching sets mutate underneath it, so the read path needs no lock at all.
    /// <para>
    /// Rules are stored punycoded and lower cased, because that is the only form in which a unicode host
    /// and its <c>xn--</c> spelling compare equal.
    /// </para>
    /// </remarks>
    internal sealed class PublicSuffixRules
    {
        /// <summary>Plain rules - <c>com</c>, <c>co.uk</c>.</summary>
        private readonly HashSet<string> _rules;

        /// <summary>The parent of a wildcard rule, so <c>*.ck</c> is held as <c>ck</c>.</summary>
        private readonly HashSet<string> _wildcards;

        /// <summary>The body of an exception rule, so <c>!www.ck</c> is held as <c>www.ck</c>.</summary>
        private readonly HashSet<string> _exceptions;

        private PublicSuffixRules(HashSet<string> rules, HashSet<string> wildcards, HashSet<string> exceptions,
            bool sawIcannSection)
        {
            _rules = rules;
            _wildcards = wildcards;
            _exceptions = exceptions;
            SawIcannSection = sawIcannSection;
        }

        /// <summary>Every rule of every kind. A list that lost most of its rules is still a valid parse.</summary>
        internal int Count => _rules.Count + _wildcards.Count + _exceptions.Count;

        /// <summary>
        /// Whether the source carried the <c>===BEGIN ICANN DOMAINS===</c> marker. A proxy login page or an
        /// error document parses to a handful of junk rules without ever containing it.
        /// </summary>
        internal bool SawIcannSection { get; }

        internal bool IsRule(string labels) => _rules.Contains(labels);
        internal bool IsWildcardParent(string labels) => _wildcards.Contains(labels);
        internal bool IsException(string labels) => _exceptions.Contains(labels);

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

            var rules = new HashSet<string>(StringComparer.Ordinal);
            var wildcards = new HashSet<string>(StringComparer.Ordinal);
            var exceptions = new HashSet<string>(StringComparer.Ordinal);
            var sawIcannSection = false;

            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0)
                    continue;

                if (line.StartsWith("//", StringComparison.Ordinal))
                {
                    if (line.Contains("===BEGIN ICANN DOMAINS===", StringComparison.Ordinal))
                        sawIcannSection = true;
                    continue;
                }

                //The format allows trailing commentary after the rule itself.
                var space = line.IndexOfAny([' ', '\t']);
                var rule = space < 0 ? line : line[..space];
                if (rule.Length == 0)
                    continue;

                var target = rules;
                if (rule[0] == '!')
                {
                    rule = rule[1..];
                    target = exceptions;
                }
                else if (rule.StartsWith("*.", StringComparison.Ordinal))
                {
                    //Stored as the parent: "*.ck" is a statement about anything one label below "ck".
                    rule = rule[2..];
                    target = wildcards;
                }

                var normalised = Labels.Normalise(rule);
                if (normalised != null)
                    target.Add(normalised);
            }

            return new PublicSuffixRules(rules, wildcards, exceptions, sawIcannSection);
        }
    }
}
