using System;
using System.Buffers;
using System.Globalization;
using System.Text;

namespace TFM.PublicSuffix
{
    /// <summary>
    /// Turns a host or a rule into the text the matcher compares, and nothing else.
    /// </summary>
    /// <remarks>
    /// Kept separate from the matching itself because normalisation is where the surprises live - a leading
    /// dot, a unicode label, an address rather than a name - and each of them is worth a test that does not
    /// have to reason about suffix rules at the same time.
    /// </remarks>
    internal static class Labels
    {
        /// <summary>
        /// What nearly every host is made of. One made of nothing else is already trimmed, lower case and
        /// ASCII, and is not IPv6, so a single scan settles four questions at once.
        /// </summary>
        private static readonly SearchValues<char> _ordinary =
            SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-.");

        /// <summary>
        /// Trims and lower cases a host, and drops the trailing dot of a fully qualified name. Allocates
        /// nothing when the host is already in that form, which it nearly always is.
        /// </summary>
        internal static string Tidy(string host)
        {
            var value = host.Trim().ToLowerInvariant();
            return value.Length > 1 && value[^1] == '.' ? value[..^1] : value;
        }

        /// <summary>
        /// Splits the work of reading a host into the text to answer with and the text to match on.
        /// </summary>
        /// <param name="host">The host as it arrived: any case, unicode or <c>xn--</c>.</param>
        /// <param name="name">
        /// The host's own labels, lower cased and separated by plain dots. Results are cut from this, so a
        /// unicode host yields a unicode answer and an <c>xn--</c> host yields an <c>xn--</c> one, which is
        /// what the Public Suffix List's own test vectors require.
        /// </param>
        /// <param name="match">
        /// The same labels punycoded, and the same instance as <paramref name="name"/> for an ASCII host.
        /// Rules are stored this way, because it is the only form in which a unicode host and its
        /// <c>xn--</c> spelling compare equal.
        /// </param>
        /// <returns>
        /// False when the input is not a domain name at all: blank, an address, or carrying an empty label
        /// such as the leading dot in <c>.example.com</c>.
        /// </returns>
        internal static bool TryNormalise(string? host, out string name, out string match)
        {
            name = match = string.Empty;
            if (string.IsNullOrEmpty(host))
                return false;

            var isOrdinary = !host.AsSpan().ContainsAnyExcept(_ordinary);
            var value = isOrdinary && host[^1] != '.' ? host : Tidy(host);
            if (value.Length == 0)
                return false;

            var ascii = value;
            if (!isOrdinary && !Ascii.IsValid(value))
            {
                //IDNA treats these three as label separators as well, and browsers follow it.
                value = Tidy(value.Replace('\u3002', '.').Replace('\uFF0E', '.').Replace('\uFF61', '.'));
                if (ToAscii(value) is not { } converted)
                    return false;
                ascii = converted;
            }

            //A colon or bracket means IPv6, in either its bare or its Host header spelling.
            if (!isOrdinary && ascii.AsSpan().IndexOfAny(':', '[', ']') >= 0)
                return false;
            if (HasEmptyLabel(ascii) || EndsInNumber(ascii))
                return false;

            name = value;
            match = ascii;
            return true;
        }

        /// <summary>
        /// Where the last <paramref name="count"/> labels of a name start, or -1 when it has fewer.
        /// </summary>
        internal static int StartOfLast(ReadOnlySpan<char> name, int count)
        {
            var end = name.Length;
            while (count-- > 0)
            {
                if (end < 0)
                    return -1;
                end = name[..end].LastIndexOf('.');
            }
            return end + 1;
        }

        private static bool HasEmptyLabel(string value) =>
            value[0] == '.' || value[^1] == '.' || value.Contains("..", StringComparison.Ordinal);

        /// <summary>
        /// Whether the last label is a number, which makes the host an IPv4 address or a malformed one.
        /// </summary>
        /// <remarks>
        /// The test browsers apply (https://url.spec.whatwg.org/#ends-in-a-number-checker). Asking whether
        /// the host parses as an address is not enough: <c>256.1.1.1</c> does not, and would come back as
        /// the domain <c>1.1</c>. No top level domain is numeric.
        /// </remarks>
        private static bool EndsInNumber(string value)
        {
            var last = value.AsSpan(value.LastIndexOf('.') + 1);
            if (!char.IsAsciiDigit(last[0]))
                return false;
            if (last.StartsWith("0x", StringComparison.Ordinal))
                return last[2..].IndexOfAnyExcept("0123456789abcdef") < 0;
            return !last.ContainsAnyExceptInRange('0', '9');
        }

        /// <summary>The name with every label punycoded, or null when one will not convert.</summary>
        private static string? ToAscii(string value)
        {
            //Allocated per call rather than shared: IdnMapping makes no thread safety guarantee for its
            //instance members, and this path is rare enough that the allocation does not matter.
            var mapping = new IdnMapping { AllowUnassigned = true, UseStd3AsciiRules = false };
            var labels = value.Split('.');
            for (var i = 0; i < labels.Length; i++)
            {
                if (Ascii.IsValid(labels[i]))
                    continue;

                try
                {
                    labels[i] = mapping.GetAscii(labels[i]);
                }
                catch (ArgumentException)
                {
                    return null; //not a label any registry would accept, so it can match no rule
                }

                //A single label that maps to several would shift every label to the left of it.
                if (labels[i].Contains('.'))
                    return null;
            }
            return string.Join('.', labels);
        }
    }
}
