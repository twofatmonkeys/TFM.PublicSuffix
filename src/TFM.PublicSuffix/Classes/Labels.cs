using System;
using System.Globalization;
using System.Net;

namespace TFM.PublicSuffix
{
    /// <summary>
    /// Turns a host or a rule into the labels the matcher compares, and nothing else.
    /// </summary>
    /// <remarks>
    /// Kept separate from the matching itself because normalisation is where the surprises live - a leading
    /// dot, a unicode label, an address rather than a name - and each of them is worth a test that does not
    /// have to reason about suffix rules at the same time.
    /// </remarks>
    internal static class Labels
    {
        /// <summary>
        /// The lower cased, punycoded form of a dotted name, or null when it is not one.
        /// </summary>
        internal static string? Normalise(string? value)
        {
            if (!TrySplit(value, out _, out var match))
                return null;
            return string.Join('.', match);
        }

        /// <summary>
        /// Splits a host into the labels to return and the labels to match on.
        /// </summary>
        /// <param name="host">The host to split, as it arrived: any case, unicode or <c>xn--</c>.</param>
        /// <param name="original">
        /// The host's own labels, lower cased but otherwise untouched. Results are sliced from these so that
        /// a unicode host yields a unicode answer and an <c>xn--</c> host yields an <c>xn--</c> one, which is
        /// what the Public Suffix List's own test vectors require.
        /// </param>
        /// <param name="match">
        /// The same labels punycoded. Rules are stored this way, and it is the only form in which a unicode
        /// host and its <c>xn--</c> spelling compare equal.
        /// </param>
        /// <returns>False when the input is not a domain name at all - blank, an address, or carrying an
        /// empty label such as the leading dot in <c>.example.com</c>.</returns>
        internal static bool TrySplit(string? host, out string[] original, out string[] match)
        {
            original = [];
            match = [];

            if (string.IsNullOrWhiteSpace(host))
                return false;

            var value = host.Trim().ToLowerInvariant();

            //A single trailing dot is the fully qualified spelling of the same name. Any other empty label
            //is malformed, and is rejected below rather than silently collapsed.
            if (value.EndsWith('.'))
                value = value[..^1];
            if (value.Length == 0)
                return false;

            //An address is not a name and has no registrable part - a cookie cannot be scoped to one. The
            //bracket and colon checks catch IPv6 in both the bare and the Host header spellings.
            if (value.IndexOfAny([':', '[', ']']) >= 0 || IPAddress.TryParse(value, out _))
                return false;

            var labels = value.Split('.');
            var ascii = new string[labels.Length];
            for (var i = 0; i < labels.Length; i++)
            {
                var converted = ToAscii(labels[i]);
                if (converted == null)
                    return false;
                ascii[i] = converted;
            }

            original = labels;
            match = ascii;
            return true;
        }

        /// <summary>
        /// One label as punycode, or null when it is empty or will not convert.
        /// </summary>
        /// <remarks>
        /// The ASCII fast path is not just an optimisation: almost every host seen in practice is already
        /// ASCII, and <see cref="IdnMapping"/> is allocated only on the rare occasion that one is not.
        /// </remarks>
        private static string? ToAscii(string label)
        {
            if (label.Length == 0)
                return null;

            var ascii = true;
            foreach (var c in label)
                if (!char.IsAscii(c))
                {
                    ascii = false;
                    break;
                }
            if (ascii)
                return label;

            try
            {
                //Allocated per call rather than shared: IdnMapping makes no thread safety guarantee for its
                //instance members, and this path is rare enough that the allocation does not matter.
                return new IdnMapping { AllowUnassigned = true, UseStd3AsciiRules = false }.GetAscii(label);
            }
            catch (ArgumentException)
            {
                return null; //not a label any registry would accept, so it can match no rule
            }
        }
    }
}
