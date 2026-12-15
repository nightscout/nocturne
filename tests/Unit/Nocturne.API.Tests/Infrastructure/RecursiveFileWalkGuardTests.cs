using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A test walks a directory tree only through <c>RepoTree.EnumerateFiles</c>. A recursive walk of its
/// own follows the pnpm junctions under <c>node_modules</c> in a checkout where <c>pnpm install</c> ran, and the
/// test host never finishes.
/// </summary>
/// <remarks>
/// A walk is any expression the model binds to the constant <c>System.IO.SearchOption.AllDirectories</c>,
/// however it is spelt, any <c>System.IO.EnumerationOptions.RecurseSubdirectories</c> written by anything but a plain
/// assignment of the constant <c>false</c>, and any listing of subdirectories through <c>Directory</c> or <c>DirectoryInfo</c>.
/// The scan binds only the files that name a directory, a <c>SearchOption</c> or an <c>EnumerationOptions</c>, and fails
/// on a name it reads that the model cannot bind. A walk through a constant held in a file that names none of those, or
/// through a file-system API that takes neither option, is not seen.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class RecursiveFileWalkGuardTests
{
    private const string RepoTreeSource = "tests/Shared/Nocturne.Tests.RepoTree/RepoTree.cs";

    private const string SearchOption = "System.IO.SearchOption";

    private const string EnumerationOptions = "System.IO.EnumerationOptions";

    private static readonly string[] Directories = ["System.IO.Directory", "System.IO.DirectoryInfo"];

    private static readonly string[] Mentions = ["Director", "SearchOption", "EnumerationOptions", "RecurseSubdirectories"];

    private static readonly HashSet<string> DirectoryListings = ["GetDirectories", "EnumerateDirectories"];

    private sealed record Scan(IReadOnlyList<int> Walks, IReadOnlyList<string> Unbound);

    [Fact]
    public void No_test_walks_a_directory_tree_except_through_RepoTree()
    {
        var compilation = RepoCompilation.Under("tests");
        var scans = compilation.SyntaxTrees
            .Where(tree => tree.FilePath.StartsWith("tests/", StringComparison.Ordinal) && tree.FilePath != RepoTreeSource)
            .Where(tree => Mentions.Any(mention => tree.GetText().ToString().Contains(mention, StringComparison.Ordinal)))
            .AsParallel()
            .Select(tree => (tree.FilePath, Scan: ScanOf(compilation, tree)))
            .ToList();

        scans.SelectMany(scan => scan.Scan.Unbound.Select(name => $"{scan.FilePath}: {name}"))
            .Should().BeEmpty("a name the scan reads that does not bind proves nothing about the walk it sits in");
        scans.SelectMany(scan => scan.Scan.Walks.Select(line => $"{scan.FilePath}:{line}")).OrderBy(walk => walk, StringComparer.Ordinal)
            .Should().BeEmpty("a recursive walk outside RepoTree.EnumerateFiles enters node_modules and hangs");
    }

    [Theory]
    [InlineData("", "var f = Directory.EnumerateFiles(root, \"*.cs\", SearchOption.AllDirectories);")]
    [InlineData("", "var f = Directory.GetFiles(root, \"*\", System.IO.SearchOption.AllDirectories);")]
    [InlineData("", "var f = Directory.GetFiles(root, \"*\", global::System.IO.SearchOption.AllDirectories);")]
    [InlineData("using SO = System.IO.SearchOption;", "var f = Directory.EnumerateFiles(root, \"*\", SO.AllDirectories);")]
    [InlineData("using static System.IO.SearchOption;", "var f = Directory.EnumerateFiles(root, \"*\", AllDirectories);")]
    [InlineData("", "var f = Directory.GetFiles(root, \"*\", (SearchOption)1);")]
    [InlineData("", "var f = Directory.GetFiles(root, \"*\", (SearchOption.AllDirectories));")]
    [InlineData("", "var f = new DirectoryInfo(root).EnumerateFileSystemInfos(\"*\", SearchOption.AllDirectories);")]
    [InlineData("", "var o = new EnumerationOptions { RecurseSubdirectories = true };")]
    [InlineData("", "var o = new System.IO.EnumerationOptions { RecurseSubdirectories = deep };")]
    [InlineData("", "var o = new EnumerationOptions(); o.RecurseSubdirectories = true;")]
    [InlineData("", "var o = new EnumerationOptions();\n        o.RecurseSubdirectories = true;\n        var f = Directory.GetFiles(root, \"*\", o);")]
    [InlineData("", "EnumerationOptions o = new();\n        o.RecurseSubdirectories = true;")]
    [InlineData("", "EnumerationOptions? o = new();\n        o?.RecurseSubdirectories = true;")]
    [InlineData("", "var o = new EnumerationOptions(); int n;\n        (o.RecurseSubdirectories, n) = (true, 1);")]
    [InlineData("", "var o = new EnumerationOptions { RecurseSubdirectories = !false };\n")]
    [InlineData("", "var d = Directory.GetDirectories(root);")]
    [InlineData("using static System.IO.Directory;", "var d = EnumerateDirectories(root);")]
    [InlineData("", "var d = new DirectoryInfo(root).EnumerateDirectories();")]
    public void The_guard_sees_a_recursive_walk(string usings, string statement) =>
        Expect(Snippet(usings, statement), walks: 1);

    [Theory]
    [InlineData("", "var f = Directory.EnumerateFiles(root, \"*.cs\", SearchOption.TopDirectoryOnly);")]
    [InlineData("", "var o = new EnumerationOptions { RecurseSubdirectories = false };")]
    [InlineData("", "var o = new EnumerationOptions(); o.RecurseSubdirectories = false;")]
    [InlineData("", "var f = Directory.GetFiles(root, \"*.dll\");")]
    [InlineData("", "var f = RepoTree.EnumerateFiles(root, \"*.cs\");")]
    [InlineData("using static System.IO.SearchOption;", "var f = Directory.GetFiles(root, \"*\", TopDirectoryOnly);")]
    [InlineData("using SO = System.IO.SearchOption;", "var f = Directory.GetFiles(root, \"*\", SO.TopDirectoryOnly);")]
    [InlineData("", "var o = new Other { RecurseSubdirectories = true, AllDirectories = 1 };")]
    [InlineData("", "var d = new Other().GetDirectories();")]
    public void The_guard_passes_a_walk_that_does_not_recurse(string usings, string statement) =>
        Expect(Snippet(usings, statement), walks: 0);

    [Fact]
    public void The_guard_sees_a_constant_that_holds_AllDirectories_where_it_is_declared_and_where_it_is_used() =>
        Expect(
            Snippet("using Deep = System.IO.SearchOption;", "const Deep Everything = Deep.AllDirectories; var f = Directory.GetFiles(root, \"*\", Everything);"),
            walks: 2);

    [Fact]
    public void The_guard_reports_a_name_it_cannot_bind() =>
        ScanOf(Snippet("", "var f = Directory.GetFiles(root, \"*\", Missing.AllDirectories);")).Unbound.Should().NotBeEmpty();

    private static void Expect((CSharpCompilation Compilation, SyntaxTree Tree) snippet, int walks)
    {
        var scan = ScanOf(snippet);

        scan.Unbound.Should().BeEmpty();
        scan.Walks.Should().HaveCount(walks);
    }

    private static (CSharpCompilation Compilation, SyntaxTree Tree) Snippet(string usings, string statement)
    {
        var compilation = RepoCompilation.OfSnippet(
            $"{usings}\nclass Other {{ public bool RecurseSubdirectories; public int AllDirectories; public string[] GetDirectories() => []; }}\n"
            + $"class C {{ void M(string root, bool deep) {{ {statement} }} }}");
        return (compilation, RepoCompilation.SnippetTree(compilation));
    }

    private static Scan ScanOf((CSharpCompilation Compilation, SyntaxTree Tree) snippet) =>
        ScanOf(snippet.Compilation, snippet.Tree);

    private static Scan ScanOf(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var searchOption = compilation.GetTypeByMetadataName(SearchOption);
        var allDirectories = searchOption?.GetMembers("AllDirectories").OfType<IFieldSymbol>().Single().ConstantValue;
        var nodes = tree.GetRoot().DescendantNodes().ToList();
        var unbound = new List<string>();

        var recursive = nodes.OfType<ExpressionSyntax>()
            .Where(expression => SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(expression).Type, searchOption)
                && model.GetConstantValue(expression) is { HasValue: true } constant && Equals(constant.Value, allDirectories))
            .ToHashSet<SyntaxNode>();

        var recursiveOptions = new List<SyntaxNode>();
        var listings = new List<SyntaxNode>();

        foreach (var name in nodes.OfType<IdentifierNameSyntax>().Where(name => name.Identifier.ValueText is "RecurseSubdirectories" or "AllDirectories" || DirectoryListings.Contains(name.Identifier.ValueText)))
        {
            var symbol = model.Bound(name);
            if (symbol is null)
            {
                unbound.Add(name.Parent?.ToString() ?? name.ToString());
                continue;
            }

            var target = name.Operand();
            if (symbol.IsMember(EnumerationOptions, "RecurseSubdirectories") && target.IsWritten()
                && !(target.Parent is AssignmentExpressionSyntax assignment && assignment.Left == target
                    && model.GetConstantValue(assignment.Right) is { HasValue: true, Value: false }))
            {
                recursiveOptions.Add(target);
            }
        }

        foreach (var call in nodes.OfType<InvocationExpressionSyntax>())
        {
            var method = model.Bound(call) as IMethodSymbol;
            if (method is not null && DirectoryListings.Contains(method.Name) && Directories.Any(type => method.ContainingType.ToDisplayString() == type))
                listings.Add(call);
        }

        var hits = recursive.Where(node => !recursive.Contains(node.Parent!)).Concat(recursiveOptions).Concat(listings);
        return new Scan([.. hits.Select(node => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1)], unbound);
    }
}
