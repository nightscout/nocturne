using System.Collections.Frozen;
using System.Text;
using AngleSharp.Html;

namespace Nocturne.API.Services.Legacy;

/// <summary>
/// Decodes character references as the <c>entities</c> package's <c>decodeHTML</c> does in legacy mode: the
/// HTML5 named set, the legacy names with no semicolon, and numeric references with or without one.
/// </summary>
internal static class HtmlEntityDecoder
{
    private const int LongestName = 32;

    /// <summary>
    /// The C1 code points <c>entities</c>' <c>replaceCodePoint</c> reads as Windows-1252, as an HTML5 parser
    /// does; the five it leaves out (0x81, 0x8D, 0x8F, 0x90, 0x9D) decode as themselves.
    /// </summary>
    private static readonly FrozenDictionary<int, int> WindowsC1 = new Dictionary<int, int>
    {
        [0x80] = 0x20AC,
        [0x82] = 0x201A,
        [0x83] = 0x0192,
        [0x84] = 0x201E,
        [0x85] = 0x2026,
        [0x86] = 0x2020,
        [0x87] = 0x2021,
        [0x88] = 0x02C6,
        [0x89] = 0x2030,
        [0x8A] = 0x0160,
        [0x8B] = 0x2039,
        [0x8C] = 0x0152,
        [0x8E] = 0x017D,
        [0x91] = 0x2018,
        [0x92] = 0x2019,
        [0x93] = 0x201C,
        [0x94] = 0x201D,
        [0x95] = 0x2022,
        [0x96] = 0x2013,
        [0x97] = 0x2014,
        [0x98] = 0x02DC,
        [0x99] = 0x2122,
        [0x9A] = 0x0161,
        [0x9B] = 0x203A,
        [0x9C] = 0x0153,
        [0x9E] = 0x017E,
        [0x9F] = 0x0178,
    }.ToFrozenDictionary();

    public static string Decode(string text)
    {
        var amp = text.IndexOf('&');
        if (amp < 0)
            return text;

        var decoded = new StringBuilder(text.Length);
        var start = 0;
        while (amp >= 0)
        {
            decoded.Append(text, start, amp - start);
            start = amp + ReferenceAt(text, amp, decoded);
            amp = text.IndexOf('&', start);
        }

        return decoded.Append(text, start, text.Length - start).ToString();
    }

    private static int ReferenceAt(string text, int amp, StringBuilder decoded)
    {
        if (amp + 1 < text.Length && text[amp + 1] == '#')
        {
            var consumed = NumericAt(text, amp, decoded);
            if (consumed > 0)
                return consumed;
        }
        else
        {
            for (var length = Math.Min(LongestName, text.Length - amp - 1); length >= 2; length--)
            {
                var symbol = HtmlEntityProvider.Resolver.GetSymbol(text.Substring(amp + 1, length));
                if (symbol is not null)
                {
                    decoded.Append(symbol);
                    return length + 1;
                }
            }
        }

        decoded.Append('&');
        return 1;
    }

    private static int NumericAt(string text, int amp, StringBuilder decoded)
    {
        var hex = amp + 2 < text.Length && text[amp + 2] is 'x' or 'X';
        var digitsFrom = amp + (hex ? 3 : 2);
        var end = digitsFrom;
        long code = 0;
        while (end < text.Length && (hex ? char.IsAsciiHexDigit(text[end]) : char.IsAsciiDigit(text[end])))
        {
            code = Math.Min(code * (hex ? 16 : 10) + Convert.ToInt32(text[end].ToString(), 16), 0x110000);
            end++;
        }

        if (end == digitsFrom)
            return 0;

        if (end < text.Length && text[end] == ';')
            end++;

        var scalar = code is 0 or > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF
            ? 0xFFFD
            : WindowsC1.GetValueOrDefault((int)code, (int)code);
        decoded.Append(char.ConvertFromUtf32(scalar));
        return end - amp;
    }
}
