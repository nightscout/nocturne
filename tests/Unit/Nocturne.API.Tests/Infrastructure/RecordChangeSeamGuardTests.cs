using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Core.Contracts.Events;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A V4 write reaches its subscribers only through <see cref="IRecordChangePublisher"/>: no per-type
/// broadcaster port survives under <c>src</c>, and in Infrastructure only the publisher knows the
/// subscribers, so no repository can call one past the stage order.
/// </summary>
/// <remarks>
/// The broadcaster port is gone, so no symbol is left to bind and its rule stays a text match on the
/// name. The subscriber rule reads the bound sources: a file references the subscribers when a name in
/// it binds to <see cref="IRecordChangeSubscriber"/> or one of its members, or an expression in it has
/// that type, however it is spelt.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class RecordChangeSeamGuardTests
{
    private const string Publisher = "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/RecordChangePublisher.cs";

    private const string Subscriber = "Nocturne.Core.Contracts.Events.IRecordChangeSubscriber";

    [Fact]
    public void No_source_names_the_per_type_broadcaster_port()
    {
        RepoSources.Src
            .Where(file => file.Text.Contains("IV4RecordBroadcaster", StringComparison.Ordinal))
            .Select(file => file.Path)
            .Should().BeEmpty("a V4 write announces through IRecordChangePublisher");
    }

    [Fact]
    public void Only_the_publisher_references_the_subscribers_in_infrastructure()
    {
        var compilation = RepoCompilation.Under("src");
        var spellings = Spellings(compilation);
        var trees = RepoSources.Under("src/Infrastructure/Nocturne.Infrastructure.Data")
            .Where(file => spellings.Any(spelling => file.Text.Contains(spelling, StringComparison.Ordinal)))
            .Select(file => file.Tree)
            .ToList();

        trees.SelectMany(tree => compilation.Unresolved(tree)).Should().BeEmpty("a reference the scan cannot bind may be a subscriber");
        trees.Where(tree => References(compilation, tree)).Select(tree => tree.FilePath)
            .Should().Equal([Publisher], "subscribers run only in the publisher's stage order");
    }

    [Theory]
    [InlineData("using S = Nocturne.Core.Contracts.Events.IRecordChangeSubscriber;\nclass C { void M(S s) { } }")]
    [InlineData("class C { void M(Nocturne.Core.Contracts.Events.IRecordChangeSubscriber s) { } }")]
    [InlineData("class C { object M(Hub h) { var s = h.First(); return s.Stage; } }")]
    public void The_guard_sees_a_subscriber_however_it_is_spelt(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);
        var tree = RepoCompilation.SnippetTree(compilation);

        compilation.Unresolved(tree).Should().BeEmpty();
        References(compilation, tree).Should().BeTrue();
    }

    [Fact]
    public void A_global_alias_puts_a_file_in_the_scan()
    {
        var compilation = RepoCompilation.OfSnippet(
            "class C { void M(Sub s) { } }",
            "global using Sub = Nocturne.Core.Contracts.Events.IRecordChangeSubscriber;");

        Spellings(compilation).Should().Contain("Sub");
        References(compilation, RepoCompilation.SnippetTree(compilation)).Should().BeTrue();
    }

    [Fact]
    public void A_file_that_names_only_the_publisher_does_not_reference_the_subscribers()
    {
        var compilation = RepoCompilation.OfSnippet("class C { void M(Nocturne.Core.Contracts.Events.IRecordChangePublisher p) { } }");

        References(compilation, RepoCompilation.SnippetTree(compilation)).Should().BeFalse();
    }

    private const string Support =
        "class Hub { public Nocturne.Core.Contracts.Events.IRecordChangeSubscriber First() => null!; }";

    /// <summary>The text a file that references a subscriber has to hold: the type's name, a member's, or a global alias of it.</summary>
    private static HashSet<string> Spellings(CSharpCompilation compilation) =>
    [
        "IRecordChangeSubscriber", nameof(IRecordChangeSubscriber.Stage), nameof(IRecordChangeSubscriber.OnChangedAsync),
        .. compilation.GlobalAliases(IsSubscriber),
    ];

    private static bool References(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);

        return tree.GetRoot().DescendantNodes().OfType<ExpressionSyntax>()
            .Any(expression => IsSubscriber(model.Bound(expression)) || IsSubscriber(model.GetTypeInfo(expression).Type));
    }

    private static bool IsSubscriber(ISymbol? symbol) => symbol switch
    {
        null => false,
        IArrayTypeSymbol array => IsSubscriber(array.ElementType),
        INamedTypeSymbol type => type.OriginalDefinition.ToDisplayString() == Subscriber || type.TypeArguments.Any(IsSubscriber),
        _ => symbol.ContainingType?.OriginalDefinition.ToDisplayString() == Subscriber,
    };
}
