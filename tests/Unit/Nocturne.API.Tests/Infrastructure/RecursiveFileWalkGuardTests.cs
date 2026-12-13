using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A test walks a directory tree only through <see cref="RepoTree.EnumerateFiles"/>. A recursive walk of its
/// own follows the pnpm junctions under <c>node_modules</c> in a checkout where <c>pnpm install</c> ran, and the
/// test host never finishes.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class RecursiveFileWalkGuardTests
{
    private const string RepoTreeSource = "tests/Shared/Nocturne.Tests.RepoTree/RepoTree.cs";

    private static readonly HashSet<string> DirectoryListings = ["GetDirectories", "EnumerateDirectories"];

    [Fact]
    public void No_test_walks_a_directory_tree_except_through_RepoTree()
    {
        var walks = RepoSources.Tests
            .Where(file => file.Path != RepoTreeSource)
            .SelectMany(file => RecursiveWalksIn(file.Tree.GetRoot()).Select(line => $"{file.Path}:{line}"))
            .ToList();

        walks.Should().BeEmpty("a recursive walk outside RepoTree.EnumerateFiles enters node_modules and hangs");
    }

    [Theory]
    [InlineData("var f = Directory.EnumerateFiles(root, \"*.cs\", SearchOption.AllDirectories);")]
    [InlineData("var f = Directory.GetFiles(root, \"*\", System.IO.SearchOption.AllDirectories);")]
    [InlineData("var f = Directory.EnumerateFiles(root, \"*\", SO.AllDirectories);")]
    [InlineData("var f = Directory.EnumerateFiles(root, \"*\", AllDirectories);")]
    [InlineData("var f = new DirectoryInfo(root).EnumerateFileSystemInfos(\"*\", SearchOption.AllDirectories);")]
    [InlineData("var o = new EnumerationOptions { RecurseSubdirectories = true };")]
    [InlineData("var o = new EnumerationOptions(); o.RecurseSubdirectories = true;")]
    [InlineData("var d = Directory.GetDirectories(root);")]
    [InlineData("var d = new DirectoryInfo(root).EnumerateDirectories();")]
    public void The_guard_sees_a_recursive_walk(string statement) =>
        RecursiveWalksIn(Method(statement)).Should().ContainSingle();

    [Theory]
    [InlineData("var f = Directory.EnumerateFiles(root, \"*.cs\", SearchOption.TopDirectoryOnly);")]
    [InlineData("var o = new EnumerationOptions { RecurseSubdirectories = false };")]
    [InlineData("var o = new EnumerationOptions(); o.RecurseSubdirectories = false;")]
    [InlineData("var f = Directory.GetFiles(root, \"*.dll\");")]
    [InlineData("var f = RepoTree.EnumerateFiles(root, \"*.cs\");")]
    public void The_guard_passes_a_walk_that_does_not_recurse(string statement) =>
        RecursiveWalksIn(Method(statement)).Should().BeEmpty();

    private static SyntaxNode Method(string statement) =>
        CSharpSyntaxTree.ParseText($"class C {{ void M(string root) {{ {statement} }} }}").GetRoot();

    private static IEnumerable<int> RecursiveWalksIn(SyntaxNode root)
    {
        var allDirectories = root.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(name => name.Identifier.Text == "AllDirectories");

        var recurseOption = root.DescendantNodes().OfType<AssignmentExpressionSyntax>()
            .Where(assignment => AssignedName(assignment.Left) == "RecurseSubdirectories"
                && !assignment.Right.IsKind(SyntaxKind.FalseLiteralExpression));

        var directoryListings = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression is MemberAccessExpressionSyntax access
                && DirectoryListings.Contains(access.Name.Identifier.Text));

        return allDirectories.Cast<SyntaxNode>().Concat(recurseOption).Concat(directoryListings)
            .Select(node => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
    }

    private static string? AssignedName(ExpressionSyntax left) => left switch
    {
        IdentifierNameSyntax name => name.Identifier.Text,
        MemberAccessExpressionSyntax access => access.Name.Identifier.Text,
        _ => null,
    };
}
