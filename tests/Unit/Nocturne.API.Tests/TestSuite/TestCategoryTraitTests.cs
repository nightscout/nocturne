using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.TestSuite;

/// <summary>
/// CI runs its suites under <c>Category!=Integration</c>, and the whole-solution commands add
/// <c>Category!=Performance</c> to keep the BenchmarkDotNet runners in <c>tests/Performance</c> out
/// of an ordinary run. Either trait removes a test from a run, so a test that wears one without
/// needing it runs nowhere on CI and can rot to red locally while CI stays green.
/// </summary>
/// <remarks>
/// The Integration trait is earned by binding to an xUnit fixture — <c>[Collection]</c>,
/// <c>IClassFixture&lt;&gt;</c> or <c>ICollectionFixture&lt;&gt;</c>, on the class or on a base
/// class — or by deriving from <c>MigratedDatabase</c>, which gives each test a database of its own.
/// That is what makes the container, host or database it needs a real reason to sit out a
/// CI run. The Performance trait is earned by measuring a resource the runner cannot promise — a
/// wall-clock duration, allocated bytes, or a BenchmarkDotNet run — and only in
/// <c>tests/Performance</c>, the tree the whole-solution filter exists to skip.
/// <para>
/// A source scan rather than a reflection one: each test project builds its own assembly and no test
/// process loads the others, so reflection can only ever see the project it runs in. The scan binds
/// the <c>tests</c> sources, so a trait counts when its attribute binds to <c>Xunit.TraitAttribute</c>
/// and its arguments fold to the category, however they are spelt (an alias, a constant), and a fixture
/// binding counts when the type, or a type it derives from, carries <c>Xunit.CollectionAttribute</c> or
/// implements <c>IClassFixture&lt;&gt;</c> or <c>ICollectionFixture&lt;&gt;</c>. A measurement is still read by
/// name: the compilation does not reference BenchmarkDotNet, and a missed spelling there leaves the
/// trait unearned, so it fails rather than passes.
/// </para>
/// </remarks>
[Trait("Category", "Guard")]
public class TestCategoryTraitTests
{
    private const string IntegrationTrait = "Integration";
    private const string PerformanceTrait = "Performance";

    private static readonly IReadOnlyList<ScannedFile> Files = Scan();

    private static readonly IReadOnlyList<TestType> Types =
        [.. Files.SelectMany(file => file.Types)];

    [Fact]
    public void TheScanBindsEveryTraitAndFixture()
    {
        Files.SelectMany(file => file.Unbound).Should().BeEmpty(
            "a trait or a base type the scan cannot bind may hide a trait or the fixture that earns it");
    }

    [Fact]
    public void NoTestCarriesTheIntegrationTraitWithoutAFixture()
    {
        var offenders = Types
            .Where(type => type.Traits.Contains(IntegrationTrait) && !type.FixtureBound && !type.OwnsDatabase)
            .Select(type => $"{type.Name} ({type.Path})")
            .ToList();

        offenders.Should().BeEmpty(
            "CI filters its unit suite on Category!=Integration, so tagging a test that binds no " +
            "fixture drops it from every CI run and leaves it to fail only on developer machines; a " +
            "test that needs no fixture is a unit test and belongs under tests/Unit, untagged");
    }

    [Fact]
    public void NoTestCarriesThePerformanceTraitWithoutMeasuringAResource()
    {
        var offenders = Types
            .SelectMany(type => type.Methods.Select(method => (type, method)))
            .Where(pair =>
                (pair.method.Traits.Contains(PerformanceTrait)
                    || pair.type.Traits.Contains(PerformanceTrait))
                && !pair.method.MeasuresResourceUse)
            .Select(pair => $"{pair.type.Name}.{pair.method.Name} ({pair.type.Path})")
            .ToList();

        offenders.Should().BeEmpty(
            "the whole-solution test commands filter on Category!=Performance, so the trait drops a " +
            "test from those runs; it is earned by asserting a budget on a measured resource — " +
            "elapsed wall-clock, allocated bytes, or a BenchmarkDotNet run — which is what a shared " +
            "runner cannot promise, and a test that measures nothing is an ordinary test that CI " +
            "should run");
    }

    [Fact]
    public void ThePerformanceTraitLivesOnlyUnderTestsPerformance()
    {
        var offenders = Files
            .Where(file => file.Tree != "Performance")
            .SelectMany(file => file.Types)
            .Where(type =>
                type.Traits.Contains(PerformanceTrait)
                || type.Methods.Any(method => method.Traits.Contains(PerformanceTrait)))
            .Select(type => $"{type.Name} ({type.Path})")
            .ToList();

        offenders.Should().BeEmpty(
            "the filter that skips this trait is only on the whole-solution commands, and it is " +
            "there to skip the BenchmarkDotNet runners under tests/Performance; wearing it anywhere " +
            "else hides a test from those commands while the per-project and CI runs still execute " +
            "it, which is how a host-measuring assertion ends up red on a contributor's machine and " +
            "green on CI — a suite that needs a benchmark's variance handling belongs in " +
            "tests/Performance, and one that does not belongs untagged");
    }

    [Fact]
    public void TheScanSeesTheTestTrees()
    {
        // Without this the sweeps above pass by parsing nothing at all — a moved directory, a
        // changed build layout or a syntax the parser rejects would make them tests of nothing.
        Files.Where(file => file.Tree == "Unit").SelectMany(file => file.Types)
            .Should().HaveCountGreaterThan(300,
                "the unit suite is hundreds of test classes; finding almost none means the scan " +
                "lost the source tree rather than that the tree shrank");

        Files.Where(file => file.Tree == "Integration").SelectMany(file => file.Types)
            .Should().HaveCountGreaterThan(100,
                "the integration suite is hundreds of test classes, and a scan that misses the " +
                "tree cannot see an unearned trait in it");

        foreach (var file in Files.Where(file => file.MentionsCategoryTrait))
        {
            file.Types.Should().NotBeEmpty(
                "{0} declares category traits, so a scan that finds no type in it has failed to " +
                "parse the file and would miss any trait inside it",
                file.Path);
        }
    }

    [Fact]
    public void TheScanSeesTheIntegrationTraitsItGuards()
    {
        Types.Where(type => type.Traits.Contains(IntegrationTrait))
            .Should().HaveCountGreaterThan(40,
                "the integration suite tags dozens of classes, so finding none means the trait " +
                "recogniser stopped matching and the sweep over it now passes vacuously");
    }

    [Fact]
    public void TheScanSeesThePerformanceTraitsItGuards()
    {
        Types.SelectMany(type => type.Methods)
            .Where(method => method.Traits.Contains(PerformanceTrait))
            .Should().NotBeEmpty(
                "the suite carries deliberate benchmarks, so finding none means the trait " +
                "recogniser stopped matching and the sweep over it now passes vacuously");
    }

    [Fact]
    public void FixtureBindingIsResolvedThroughBaseClasses()
    {
        var inherited = Types.Where(type => !type.DeclaresFixtureBinding && type.FixtureBound);

        inherited.Should().NotBeEmpty(
            "tests bind fixtures through shared base classes, so a resolver that only reads the " +
            "class's own declaration would call those tests unearned");
    }

    [Theory]
    [InlineData("[Trait(\"Category\", Kinds.Integration)]\nclass T { }")]
    [InlineData("using Tag = Xunit.TraitAttribute;\n[Tag(\"Category\", \"Integration\")]\nclass T { }")]
    [InlineData("[global::Xunit.Trait(Kinds.Category, \"Integration\")]\nclass T { }")]
    public void TheScanSeesATraitTheNameMatchMissed(string source) =>
        ScanSnippet(source).Types.Single(type => type.Name == "T").Traits.Should().Equal(IntegrationTrait);

    [Theory]
    [InlineData("using Bound = Xunit.CollectionAttribute;\n[Bound(\"db\")]\nclass T { }")]
    [InlineData("using F = Xunit.IClassFixture<Fixture>;\nclass T : F { }")]
    [InlineData("class T : Base { }\n[Xunit.Collection(\"db\")]\nclass Base { }")]
    [InlineData("class T : Mid { }\nclass Mid : Base { }\nclass Base : Xunit.IClassFixture<Fixture> { }")]
    public void TheScanSeesAFixtureBindingTheNameMatchMissed(string source) =>
        ScanSnippet(source).Types.Single(type => type.Name == "T").FixtureBound.Should().BeTrue();

    [Fact]
    public void ABaseOfTheSameNameElsewhereDoesNotBindAFixture()
    {
        var scan = ScanSnippet("namespace A { class T : Base { } class Base { } }\nnamespace B { [Xunit.Collection(\"db\")] class Base { } }");

        scan.Unbound.Should().BeEmpty();
        scan.Types.Single(type => type.Name == "T").FixtureBound.Should().BeFalse("the name match took the base from whichever type was spelt Base");
    }

    [Theory]
    [InlineData("class T : Nocturne.Tests.Shared.Infrastructure.MigratedDatabase { }", true)]
    [InlineData("class T : Mid { }\nclass Mid : Nocturne.Tests.Shared.Infrastructure.MigratedDatabase { }", true)]
    [InlineData("class T : MigratedDatabase { }\nclass MigratedDatabase { }", false)]
    [InlineData("class T { Nocturne.Tests.Shared.Infrastructure.MigratedDatabase? _db; }", false)]
    public void OnlyAClassDerivedFromTheMigratedDatabaseOwnsOne(string source, bool owns)
    {
        var scan = ScanSnippet(source + "\nnamespace Nocturne.Tests.Shared.Infrastructure { class MigratedDatabase { } }");

        scan.Types.First(type => type.Name == "T").OwnsDatabase.Should().Be(owns);
    }

    [Fact]
    public void ATraitTheScanCannotBindIsReported() =>
        ScanSnippet("[Trait(\"Category\", Missing.Integration)]\nclass T { }").Unbound.Should().ContainSingle();

    private const string Support = """
        global using Xunit;

        class Fixture { }

        static class Kinds
        {
            public const string Category = "Category";
            public const string Integration = "Integration";
        }
        """;

    private static ScannedFile ScanSnippet(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source, Support);
        return ScanOf(compilation, RepoCompilation.SnippetTree(compilation), "tests/Unit/Snippet.cs", source);
    }

    private static List<ScannedFile> Scan()
    {
        var compilation = RepoCompilation.Under("tests");
        return [.. RepoSources.Tests.AsParallel().AsOrdered().Select(source => ScanOf(compilation, source.Tree, source.Path, source.Text))];
    }

    private static ScannedFile ScanOf(CSharpCompilation compilation, SyntaxTree tree, string path, string text)
    {
        var model = compilation.GetSemanticModel(tree);
        var unbound = new List<string>();

        var types = tree.GetRoot()
            .DescendantNodes()
            .OfType<TypeDeclarationSyntax>()
            .Select(type =>
            {
                var symbol = model.GetDeclaredSymbol(type);
                var traits = CategoryTraits(model, type.AttributeLists, unbound);
                if (traits.Count > 0 && symbol is not null)
                    unbound.AddRange(BaseTypes(symbol).Where(@base => @base.TypeKind == TypeKind.Error).Select(@base => $"{path}: {type.Identifier.ValueText} derives from {@base}"));

                return new TestType(
                    type.Identifier.ValueText,
                    path,
                    symbol is not null && DeclaresFixtureBinding(symbol),
                    symbol is not null && BaseTypes(symbol).Prepend(symbol).Any(DeclaresFixtureBinding),
                    symbol is not null && BaseTypes(symbol).Any(@base => @base.ToDisplayString() == "Nocturne.Tests.Shared.Infrastructure.MigratedDatabase"),
                    traits,
                    Methods(model, type, unbound));
            })
            .ToList();

        return new ScannedFile(
            path.Split('/')[1],
            path,
            types,
            text.Contains("Trait(\"Category\"", StringComparison.Ordinal),
            unbound);
    }

    private static List<TestMethod> Methods(SemanticModel model, TypeDeclarationSyntax type, List<string> unbound) =>
        [.. type.Members.OfType<MethodDeclarationSyntax>().Select(method => new TestMethod(
            method.Identifier.ValueText,
            CategoryTraits(model, method.AttributeLists, unbound),
            MeasuresResourceUse(method)))];

    /// <summary>
    /// A wall-clock, allocation or BenchmarkDotNet measurement in the method body — the reason a
    /// benchmark cannot be held to a shared runner's timing.
    /// </summary>
    private static bool MeasuresResourceUse(MethodDeclarationSyntax method) =>
        method.DescendantNodes().Any(node => node switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText
                is "Stopwatch" or "BenchmarkRunner" or "GetTotalMemory"
                or "GetAllocatedBytesForCurrentThread",
            InvocationExpressionSyntax invocation => IsDurationBudgetAssertion(invocation),
            _ => false,
        });

    /// <summary>
    /// A <c>TimeSpan</c> budget asserted directly, as in <c>(end - start).Should().BeLessThan(...)</c>
    /// — a clock measurement taken without a <see cref="System.Diagnostics.Stopwatch"/>.
    /// </summary>
    private static bool IsDurationBudgetAssertion(InvocationExpressionSyntax invocation) =>
        invocation.Expression is MemberAccessExpressionSyntax member
        && member.Name.Identifier.ValueText.StartsWith("BeLess", StringComparison.Ordinal)
        && invocation.ArgumentList.Arguments.Any(argument =>
            argument.Expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                .Any(identifier => identifier.Identifier.ValueText == "TimeSpan"));

    private static IEnumerable<INamedTypeSymbol> BaseTypes(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
            yield return current;
    }

    private static bool DeclaresFixtureBinding(INamedTypeSymbol type) =>
        type.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == "Xunit.CollectionAttribute")
        || type.Interfaces.Any(@interface => @interface.OriginalDefinition.ToDisplayString()
            is "Xunit.IClassFixture<TFixture>" or "Xunit.ICollectionFixture<TFixture>");

    private static HashSet<string> CategoryTraits(SemanticModel model, IEnumerable<AttributeListSyntax> lists, List<string> unbound) =>
        [.. lists.SelectMany(list => list.Attributes).Select(attribute => CategoryTrait(model, attribute, unbound)).OfType<string>()];

    private static string? CategoryTrait(SemanticModel model, AttributeSyntax attribute, List<string> unbound)
    {
        if (model.Bound(attribute) is not IMethodSymbol constructor)
        {
            if (attribute.Name.ToString().Contains("Trait", StringComparison.Ordinal))
                unbound.Add(Line(attribute));
            return null;
        }

        if (constructor.ContainingType.ToDisplayString() != "Xunit.TraitAttribute")
            return null;

        var arguments = attribute.ArgumentList?.Arguments
            .Select(argument => model.GetConstantValue(argument.Expression) is { HasValue: true, Value: string value } ? value : null)
            .ToList();
        if (arguments is null || arguments.Contains(null))
        {
            unbound.Add(Line(attribute));
            return null;
        }

        return arguments is ["Category", var category] ? category : null;
    }

    private static string Line(AttributeSyntax attribute) =>
        $"{attribute.SyntaxTree.FilePath}:{attribute.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {attribute}";

    private sealed record TestType(
        string Name,
        string Path,
        bool DeclaresFixtureBinding,
        bool FixtureBound,
        bool OwnsDatabase,
        HashSet<string> Traits,
        IReadOnlyList<TestMethod> Methods);

    private sealed record TestMethod(
        string Name,
        HashSet<string> Traits,
        bool MeasuresResourceUse);

    private sealed record ScannedFile(
        string Tree,
        string Path,
        IReadOnlyList<TestType> Types,
        bool MentionsCategoryTrait,
        IReadOnlyList<string> Unbound);
}
