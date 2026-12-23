using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Match = System.Text.RegularExpressions.Match;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Every agent session loads <c>CLAUDE.md</c>, so it holds what every task needs and, for the rest,
/// pointers: a rule stands once, in the comment on the code it is about. A pointer is a list item
/// under <see cref="PointerHeading"/> that names files and, in brackets behind each, the symbols whose
/// comments state the rule: <c>- When: `path/File.cs` (`Symbol`)</c>. A C# file needs a symbol; for
/// another file the comment at its top will do.
/// </summary>
/// <remarks>
/// It checks that the comment exists, not that it says what the pointer promises.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class ClaudeMdPointerGuardTests
{
    private const string Doc = "CLAUDE.md";
    internal const string PointerHeading = "## Read the comment before you change";
    private const int MaxBytes = 8 * 1024;

    /// <summary>How far down a file without a named symbol its opening comment may start.</summary>
    private const int OpeningLines = 5;

    /// <summary>How many lines under a comment it is still about, in a file that is not C#.</summary>
    private const int ReachOfAComment = 3;

    [GeneratedRegex(@"`(?<path>[^`\s]*/[^`\s]+|[^`\s/]+\.\w+)`(?:\s+\((?<symbols>`[\w-]+`(?:,\s+`[\w-]+`)*)\))?")]
    private static partial Regex Pointer();

    [GeneratedRegex(@"`(?<token>[^`\s]+)`")]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"^\s*(//|/\*|#(?!!|:)|<!--|--)")]
    private static partial Regex CommentLine();

    [GeneratedRegex(@"(\*/|-->)\s*$")]
    private static partial Regex CommentEnd();

    private static string Text => File.ReadAllText(Path.Combine(RepoTree.Root, Doc)).ReplaceLineEndings("\n");

    [Fact]
    public void TheFileStaysSmall() =>
        Encoding.UTF8.GetByteCount(Text).Should().BeLessThanOrEqualTo(MaxBytes,
            $"every agent session loads {Doc}: put a rule in the comment on the code it is about, and " +
            $"add a pointer to that symbol under \"{PointerHeading}\"");

    [Fact]
    public void EveryPointerNamesACommentThatExists()
    {
        PointerItems(Text).Should().NotBeEmpty($"{Doc} points to the rules under \"{PointerHeading}\"");
        Problems(Text, Read).Should().BeEmpty(
            $"a pointer in {Doc} names a file and a symbol with a comment that states the rule; when you " +
            "move or rename one, correct the pointer");
    }

    [Fact]
    public void EveryPathInTheTextExists() =>
        MissingPaths(Text, RepoTree.Root).Should().BeEmpty($"{Doc} names these paths");

    private const string Documented = """
        namespace N;
        /// <summary>The rule.</summary>
        public class Told
        {
            /// <summary>Another.</summary>
            public void Method() { }
            /// <inheritdoc />
            public void Inherited() { }
            // The third.
            private const string Field = "";
            public int Silent => 1;
        }
        """;

    [Theory]
    [InlineData("- A: `a/T.cs` (`Told`)", 0)]
    [InlineData("- A: `a/T.cs` (`Told`, `Method`, `Field`)", 0)]
    [InlineData("- A: `a/T.cs` (`Told`), `a/x.sh`", 0)]
    [InlineData("- A: `a/x.ts` (`rule`)", 0)]
    [InlineData("- A: `a/p.xml` (`Target-Name`)", 0)]
    [InlineData("- A: `a/p.xml` (`Name`)", 1)]
    [InlineData("- A: `a/T.cs` (`Gone`)", 1)]
    [InlineData("- A: `a/T.cs` (`Silent`)", 1)]
    [InlineData("- A: `a/T.cs` (`Inherited`)", 1)]
    [InlineData("- A: `a/T.cs` (`Told`, `Gone`)", 1)]
    [InlineData("- A: `a/T.cs`", 1)]
    [InlineData("- A: `a/Gone.cs` (`Told`)", 1)]
    [InlineData("- A: `a/T.cs` (`Told`), `a/Gone.sh`", 1)]
    [InlineData("- A: `a/bare.sh`", 1)]
    [InlineData("- A: `a/x.ts` (`used`)", 1)]
    [InlineData("- A: `a/x.ts` (`silent`)", 1)]
    [InlineData("- A: read the code", 1)]
    [InlineData("- A: `Told`", 1)]
    [InlineData("- A: `a/T.cs`\n  (`Gone`)", 1)]
    public void AProblemIsFound(string item, int problems)
    {
        var files = new Dictionary<string, string>
        {
            ["a/T.cs"] = Documented,
            ["a/x.sh"] = "#!/usr/bin/env bash\n# The rule.\n",
            ["a/bare.sh"] = "#!/usr/bin/env bash\nset -e\n",
            ["a/p.xml"] = "<P>\n  <!-- The rule,\n       in two lines. -->\n  <G>\n    <Target-Name />\n  </G>\n</P>\n",
            ["a/x.ts"] = "/** The rule. */\nexport function rule() {}\n\nused();\nconst silent = 1;\n",
        };

        Problems($"# Title\n\n{PointerHeading}\n\n{item}\n\n## Next\n\n- `a/none.cs`\n", files.GetValueOrDefault)
            .Should().HaveCount(problems);
    }

    [Fact]
    public void AMissingPathIsFound() =>
        MissingPaths("`src/Nowhere/X.cs`, `src/API/`, `src/**`, `scripts/test-gate.sh`, `a/b`, `src/<name>`", RepoTree.Root)
            .Should().Equal("src/Nowhere/X.cs");

    private static string? Read(string path)
    {
        var full = Path.Combine(RepoTree.Root, path);
        return File.Exists(full) ? File.ReadAllText(full).ReplaceLineEndings("\n") : null;
    }

    /// <summary>The list items of the pointer section, each joined with the lines it wraps onto.</summary>
    private static List<string> PointerItems(string text)
    {
        var items = new List<string>();
        foreach (var line in text.Split('\n').SkipWhile(line => line != PointerHeading).Skip(1)
                     .TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal)))
        {
            if (line.TrimStart().StartsWith("- ", StringComparison.Ordinal))
                items.Add(line.Trim());
            else if (items.Count > 0 && line.StartsWith("  ", StringComparison.Ordinal))
                items[^1] += " " + line.Trim();
        }
        return items;
    }

    private static List<string> Problems(string text, Func<string, string?> read)
    {
        var problems = new List<string>();
        foreach (var item in PointerItems(text))
        {
            var pointers = Pointer().Matches(item);
            if (pointers.Count == 0)
                problems.Add($"{item}: names no file");

            foreach (Match pointer in pointers)
            {
                var path = pointer.Groups["path"].Value;
                var symbols = CodeSpan().Matches(pointer.Groups["symbols"].Value).Select(m => m.Groups["token"].Value).ToList();

                if (read(path) is not { } source)
                    problems.Add($"{path}: no such file");
                else if (symbols.Count == 0 && path.EndsWith(".cs", StringComparison.Ordinal) && !path.StartsWith("scripts/", StringComparison.Ordinal))
                    problems.Add($"{path}: name the symbol whose comment states the rule");
                else if (symbols.Count == 0 && !source.Split('\n').Take(OpeningLines).Any(CommentLine().IsMatch))
                    problems.Add($"{path}: no comment at the top");
                else
                    problems.AddRange(symbols.Where(symbol => !HasComment(path, source, symbol))
                        .Select(symbol => $"{path}: no {symbol} with a comment of its own"));
            }
        }
        return problems;
    }

    private static bool HasComment(string path, string source, string symbol) =>
        path.EndsWith(".cs", StringComparison.Ordinal)
            ? CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes()
                .Where(node => Names(node).Contains(symbol)).Any(CarriesComment)
            : FollowsAComment(source.Split('\n'), symbol);

    /// <summary>Whether a line within <see cref="ReachOfAComment"/> of a comment, no blank line between, names the symbol.</summary>
    private static bool FollowsAComment(string[] lines, string symbol)
    {
        var name = new Regex($@"(?<![\w-]){Regex.Escape(symbol)}(?![\w-])");
        var reach = 0;
        foreach (var line in lines)
        {
            if (CommentLine().IsMatch(line) || CommentEnd().IsMatch(line))
                reach = ReachOfAComment;
            else if (string.IsNullOrWhiteSpace(line))
                reach = 0;
            else if (reach-- > 0 && name.IsMatch(line))
                return true;
        }
        return false;
    }

    private static IEnumerable<string> Names(SyntaxNode node) => node switch
    {
        BaseTypeDeclarationSyntax type => [type.Identifier.Text],
        MethodDeclarationSyntax method => [method.Identifier.Text],
        LocalFunctionStatementSyntax function => [function.Identifier.Text],
        PropertyDeclarationSyntax property => [property.Identifier.Text],
        EnumMemberDeclarationSyntax member => [member.Identifier.Text],
        BaseFieldDeclarationSyntax field => field.Declaration.Variables.Select(variable => variable.Identifier.Text),
        _ => [],
    };

    private static bool CarriesComment(SyntaxNode node) => node.GetLeadingTrivia().Any(trivia =>
        trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
        || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)
        || (trivia.GetStructure() is DocumentationCommentTriviaSyntax doc
            && !doc.Content.OfType<XmlEmptyElementSyntax>().Any(element => element.Name.LocalName.Text == "inheritdoc")));

    /// <summary>
    /// The code spans that start at a top-level directory of the checkout and name nothing in it. A
    /// span with a wildcard or a placeholder names no one file.
    /// </summary>
    private static IEnumerable<string> MissingPaths(string text, string root) =>
        CodeSpan().Matches(text).Select(match => match.Groups["token"].Value).Distinct()
            .Where(token => token.Contains('/') && token.IndexOfAny(['*', '<', '{', '@']) < 0)
            .Where(token => Directory.Exists(Path.Combine(root, token.Split('/')[0])))
            .Where(token => !Path.Exists(Path.Combine(root, token)));
}
