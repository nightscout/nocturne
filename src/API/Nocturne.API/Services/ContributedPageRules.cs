using System.Text;
using System.Text.RegularExpressions;

namespace Nocturne.API.Services;

/// <summary>
/// What a contributed <c>.svx</c> page may hold. The docs site compiles a page to a Svelte component,
/// so a contribution is text, components and plain values: the one script it may carry is the block of
/// component imports the content studio writes.
/// </summary>
/// <remarks>
/// The rules follow how mdsvex reads a page. It decodes a character reference and drops a backslash before
/// it writes a brace, and turns a percent-encoded brace of an address back into the brace, so each counts
/// as the brace it stands for. It declares each front matter key as a variable. A brace is literal only in
/// a fenced code block, which is recognised here in its plain form alone; in any other place, inline code
/// included, it may hold only a plain value.
/// </remarks>
public static partial class ContributedPageRules
{
    /// <summary>The front matter, then the import block, then the page.</summary>
    [GeneratedRegex(@"\A---\n(?<meta>.*?)\n---[ \t]*(?:\n|\z)", RegexOptions.Singleline)]
    private static partial Regex FrontMatter();

    [GeneratedRegex(@"\A\s*<script>[ \t]*\n(?<imports>(?:[ \t]*(?:import[^\n]*)?\n)*)[ \t]*</script>[ \t]*(?:\n|\z)")]
    private static partial Regex ImportBlock();

    [GeneratedRegex(@"^import [A-Z]\w* from (['""])(?:@nocturne/cms/components/\w+|#lib/components/docs/(?:[\w-]+/)*\w+)\.svelte\1;?$")]
    private static partial Regex ComponentImport();

    /// <summary>The first key, after comments and empty lines: it starts its line, so every indented line belongs to a key.</summary>
    [GeneratedRegex(@"\A(?:[ \t]*(?:#[^\n]*)?\n)*[A-Za-z_]\w*:(?:[ \t\n]|\z)")]
    private static partial Regex StartsWithKey();

    /// <summary>A key at the start of a line, or nested content that belongs to the key above it.</summary>
    [GeneratedRegex(@"^(?:[A-Za-z_]\w*:(?:[ \t].*)?| [ \t]*\S.*|- .*|#.*|\s*)$")]
    private static partial Regex FrontMatterLine();

    [GeneratedRegex(@"<\s*(?:/\s*)?(?:script|style|svelte:)|<[^<]*[\s""'/]on[a-z]+\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex ActiveMarkup();

    /// <summary>Markup, or a link definition, that goes on over a blank line, so a fence inside it is no code.</summary>
    [GeneratedRegex(@"<(?:pre|textarea|title|template)\b|<!|<\?|\]:", RegexOptions.IgnoreCase)]
    private static partial Regex RawTextMarkup();

    [GeneratedRegex(@"^(?<indent> {0,3})(?<fence>`{3,}|~{3,})[A-Za-z0-9+#._-]*[ \t]*$")]
    private static partial Regex FenceOpening();

    [GeneratedRegex(@"^\s*(?:`{3,}|~{3,})")]
    private static partial Regex FenceLike();

    /// <summary>A fence whose info string holds a backtick, which the highlighter writes as it is.</summary>
    [GeneratedRegex(@"(?:(?<!~)(?>~{3,})[^~\n]*`|(?<!`)(?>`{3,})[^`\n]+`)")]
    private static partial Regex FenceWithBacktick();

    private const string Percent = @"(?:%|&#0*37;?|&#x0*25;?|&percnt;?)";
    private const string Seven = @"(?:7|&#0*55;?|&#x0*37;?)";

    [GeneratedRegex(@"&(?:#0*123|#x0*7b|lcub|lbrace)(?!\w);?|" + Percent + Seven + @"(?:b|&#0*(?:66|98);?|&#x0*(?:42|62);?)", RegexOptions.IgnoreCase)]
    private static partial Regex OpeningBraceReference();

    [GeneratedRegex(@"&(?:#0*125|#x0*7d|rcub|rbrace)(?!\w);?|" + Percent + Seven + @"(?:d|&#0*(?:68|100);?|&#x0*(?:44|64);?)", RegexOptions.IgnoreCase)]
    private static partial Regex ClosingBraceReference();

    /// <summary>A placeholder: one word, one word in two pairs of braces, or a variable of the page. A word may hold hyphens.</summary>
    [GeneratedRegex(@"\A(?:\{\s*(?:(?:var:)?\w+(?:-\w+)*\s*|var:\s*)?\}|\{\{\s*\w+\s*\}\})\z")]
    private static partial Regex Placeholder();

    /// <summary>Strings, numbers, lists and objects of them. A string stands only where a value starts.</summary>
    [GeneratedRegex(@"\A(?>[\s\[\]{},:]|(?<=[\[{,:]\s*)(?:""[^""`\\&{}\n]*""|'[^'`\\&{}\n]*')|-?\d+(?:\.\d+)?(?![\w.])|(?:true|false|null)(?!\w)|[A-Za-z_]\w*(?=\s*:))*\z")]
    private static partial Regex PlainValueShape();

    /// <summary>Why the page is refused, or null when it may be proposed.</summary>
    public static string? Check(string content)
    {
        var text = content.Replace("\r\n", "\n");
        if (text.Any(ContributionValidation.IsDisallowedControlChar) || text.Contains('\r') || text.Contains('\uFEFF'))
            return "Content cannot contain control characters";

        if (FrontMatter().Match(text) is { Success: true } meta)
        {
            if (!StartsWithKey().IsMatch(meta.Groups["meta"].Value)
                || meta.Groups["meta"].Value.Split('\n').Any(line => !FrontMatterLine().IsMatch(line)))
                return "Each key of the front matter must be one word of letters, digits and underscores";
            if (ActiveMarkup().IsMatch(meta.Value))
                return MarkupReason;
            text = text[meta.Length..];
        }
        else if (text.TrimStart().StartsWith("---", StringComparison.Ordinal))
        {
            return "The front matter must be the first thing of the page, between two lines of three hyphens";
        }

        if (ImportBlock().Match(text) is { Success: true } script)
        {
            if (script.Groups["imports"].Value.Split('\n').Select(line => line.Trim())
                .Any(line => line.Length > 0 && !ComponentImport().IsMatch(line)))
                return "The script of a page can only import the components of the docs";
            text = text[script.Length..];
        }

        if (ActiveMarkup().IsMatch(text))
            return MarkupReason;

        text = WithoutFencedCode(text);
        if (FenceWithBacktick().IsMatch(text))
            return "The first line of a code block can only name its language";

        return HoldsPlainValuesOnly(ClosingBraceReference().Replace(OpeningBraceReference().Replace(text, "{"), "}"))
            ? null
            : "Braces outside a code block can only hold a plain value: a word, a number, a text in quotes, or a list of them";
    }

    private const string MarkupReason = "A page cannot contain a script, a style, a special element or an event handler";

    /// <summary>
    /// <paramref name="text"/> without its fenced code blocks, or all of it when one of its fences is not in the
    /// plain form, because then what is code and what is text is not certain.
    /// </summary>
    private static string WithoutFencedCode(string text)
    {
        if (RawTextMarkup().IsMatch(text))
            return text;

        var lines = text.Split('\n');
        var kept = new StringBuilder(text.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            if ((i == 0 || lines[i - 1].Length == 0)
                && FenceOpening().Match(lines[i]) is { Success: true } opening
                && ClosingLine(lines, i, opening) is { } end)
            {
                i = end;
                continue;
            }

            kept.Append(lines[i]).Append('\n');
        }

        var rest = kept.ToString();
        return rest.Contains("```", StringComparison.Ordinal) || rest.Contains("~~~", StringComparison.Ordinal) ? text : rest;
    }

    private static int? ClosingLine(string[] lines, int start, Match opening)
    {
        var fence = opening.Groups["fence"].Value;
        var indent = opening.Groups["indent"].Length;
        for (var i = start + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (IsBlank(line))
                continue;
            if (line.Length - line.TrimStart(' ').Length < indent)
                return null;
            if (!FenceLike().IsMatch(line))
                continue;

            var mark = line.TrimStart(' ').TrimEnd(' ', '\t');
            return line.Length - line.TrimStart(' ').Length <= 3 && mark.Length >= fence.Length && mark.All(c => c == fence[0])
                ? i
                : null;
        }

        return null;
    }

    private static bool IsBlank(string line) => line.All(c => c is ' ' or '\t');

    private static bool HoldsPlainValuesOnly(string text)
    {
        int depth = 0, start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{' && depth++ == 0)
                start = i;
            if (text[i] != '}')
                continue;
            if (--depth < 0)
                return false;
            if (depth == 0 && !IsPlainValue(text[start..(i + 1)]))
                return false;
        }

        return depth == 0;
    }

    private static bool IsPlainValue(string value) => Placeholder().IsMatch(value) || PlainValueShape().IsMatch(value);
}
