using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.TestSuite;

/// <summary>
/// A test that reads the repository checkout (source text, syntax trees, project files, the web
/// app's routes) carries <c>[Trait("Category", "Guard")]</c> on its method or its class, so
/// <c>scripts/test-gate.sh guards</c>, the pre-push hook and CI's <c>guards</c> job run it seconds
/// after a build instead of at the end of the unit suite. The Guard trait sits beside Unit: CI's
/// unit filter (<c>Category!=Integration</c>) still runs every guard.
/// </summary>
/// <remarks>
/// Reading the repository means reaching <c>RepoTree</c>, the one lookup of the checkout, directly or
/// through a helper type that reaches it (<c>RepoSources</c>, <c>MigrationSourceFiles</c>, ...), or
/// through a member of the test's own class that does. Guards live under <c>tests/Unit</c>, the
/// projects the guards mode builds: the integration, parity and performance trees read the checkout
/// to drive a host, a database or the native engine, which the guards mode does not start.
/// <para>
/// The trait also marks rules checked over the compiled types by reflection or over the EF model,
/// with no host, container or database (<c>ValidatorColumnCapTests</c>, <c>ModelSnapshotGuardTests</c>):
/// no scan can tell those from a test of behaviour, so they are tagged by hand.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class GuardTraitTests
{
    private const string GuardTrait = "Guard";
    private const string IntegrationTrait = "Integration";

    /// <summary>
    /// Helpers that read the checkout to feed a run rather than to check a rule: a test reaching the
    /// checkout only through one of them needs what it feeds, which the guards mode does not start.
    /// </summary>
    private static readonly Dictionary<string, string> HelpersThatFeedARun = new(StringComparer.Ordinal)
    {
        ["SharedPostgres"] = "reads the database init scripts under docs/postgres to start Postgres",
        ["CorpusLocator"] = "reads the alert engine corpus that the native engine replays",
    };

    private static readonly Lazy<Analysis> Repository = new(() => Analyse(
        RepoSources.Tests.Select(file => (file.Path, file.Tree))));

    [Fact]
    public void EveryTestThatReadsTheRepositoryCarriesTheGuardTrait()
    {
        var offenders = Repository.Value.Untagged.Select(offender => offender.ToString());

        string.Join(Environment.NewLine, offenders).Should().BeEmpty(
            "a test that reads the checkout is a guard, and only the Guard trait puts it in " +
            "scripts/test-gate.sh guards, the pre-push hook and CI's guards job; add " +
            "[Trait(\"Category\", \"Guard\")] to the class when every test in it reads the checkout, " +
            "otherwise to each method listed");
    }

    [Fact]
    public void EveryGuardLivesUnderTestsUnitWithoutTheIntegrationTrait()
    {
        Repository.Value.MisplacedGuards.Should().BeEmpty(
            "the guards mode builds only the projects under tests/Unit and starts no container, so a " +
            "guard elsewhere or bound to a fixture fails there or is never built; a test that needs a " +
            "fixture is not a guard");
    }

    [Fact]
    public void EveryExemptHelperStillReadsTheRepository()
    {
        HelpersThatFeedARun.Keys.Except(Repository.Value.ExemptHelpersThatRead)
            .Should().BeEmpty("an exemption for a helper that no longer reads the checkout would silently cover a future one");
    }

    [Fact]
    public void TheScanFindsTheHelpersThatReadTheRepository()
    {
        Repository.Value.ReaderTypes.Should().Contain(
            ["RepoSources", "RepoCompilation", "RepositoryTree", "MigrationSourceFiles"],
            "most guards reach the checkout through these helpers, so a resolver that stops " +
            "following them would pass with the guards untagged");
    }

    [Fact]
    public void TheScanSeesTheGuards()
    {
        Repository.Value.GuardTests.Should().BeGreaterThan(300,
            "the suite holds hundreds of guard tests, so finding few means the trait recogniser " +
            "stopped matching and the sweep now passes vacuously");
    }

    [Fact]
    public void AReadReachedThroughAHelperOrAMemberIsFound()
    {
        var analysis = Analyse([
            ("tests/Unit/P/Helper.cs", Parse("""
                static class Sources { public static string[] All => RepoTree.Read(); }
                """)),
            ("tests/Unit/P/T.cs", Parse("""
                class Mixed
                {
                    static readonly string[] Files = Sources.All;
                    [Fact] public void ReadsThroughAField() => Check(Files);
                    [Fact] public void ReadsThroughAMethod() => Scan();
                    [Fact, Trait("Category", "Guard")] public void Tagged() => Scan();
                    [Fact] public void ReadsNothing() { }
                    void Scan() => Check(Files);
                }
                [Trait("Category", "Guard")]
                class Whole { [Fact] public void Reads() => _ = Sources.All; }
                class Built { readonly string[] _files = Sources.All; [Fact] public void Runs() { } }
                [Collection("db")]
                class Bound { [Fact] public void Reads() => _ = Sources.All; }
                abstract class DbBase : IClassFixture<Db>;
                class BoundByBase : DbBase { [Fact] public void Reads() => _ = Sources.All; }
                """)),
        ]);

        analysis.Untagged.Select(offender => offender.ToString()).Should().BeEquivalentTo(
            "tests/Unit/P/T.cs: Mixed.ReadsThroughAField",
            "tests/Unit/P/T.cs: Mixed.ReadsThroughAMethod",
            "tests/Unit/P/T.cs: Built (every test)");
    }

    private static SyntaxTree Parse(string text) => CSharpSyntaxTree.ParseText(text);

    private static Analysis Analyse(IEnumerable<(string Path, SyntaxTree Tree)> files)
    {
        var types = files
            .SelectMany(file => file.Tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Select(type => new ScannedType(file.Path, type)))
            .ToList();

        var readers = new HashSet<string>(StringComparer.Ordinal) { "RepoTree" };
        var helpers = types.Where(type => type.IsTopLevel && !type.IsTestClass).ToList();
        var exemptHelpersThatRead = helpers
            .Where(helper => HelpersThatFeedARun.ContainsKey(helper.Name) && helper.Identifiers.Contains("RepoTree"))
            .Select(helper => helper.Name)
            .ToHashSet(StringComparer.Ordinal);
        List<string> found;
        do
        {
            found = [.. helpers
                .Where(helper => !HelpersThatFeedARun.ContainsKey(helper.Name)
                    && !readers.Contains(helper.Name)
                    && helper.Identifiers.Overlaps(readers))
                .Select(helper => helper.Name)];
            readers.UnionWith(found);
        } while (found.Count > 0);

        var byName = types.ToLookup(type => type.Name, StringComparer.Ordinal);

        var untagged = new List<Offender>();
        var misplacedGuards = new List<string>();
        var guardTests = 0;

        foreach (var parts in types.Where(type => type.IsTestClass).GroupBy(type => (type.Project, type.QualifiedName)))
        {
            var classTraits = parts.SelectMany(part => part.Traits).ToHashSet(StringComparer.Ordinal);
            var tests = parts.SelectMany(part => part.Tests).ToList();
            var reading = ReadingMembers(parts, readers);
            var everyTestReads = reading.Contains(".ctor")
                || parts.Any(part => part.BaseNames.Any(readers.Contains));

            var readingTests = tests
                .Where(test => everyTestReads || reading.Contains(test.Name))
                .ToList();

            guardTests += tests.Count(test => classTraits.Contains(GuardTrait) || test.Traits.Contains(GuardTrait));

            // A fixture is what earns the Integration trait (TestCategoryTraitTests), and either one
            // puts a test out of the guards mode's reach.
            var runsElsewhere = !parts.Key.Project.StartsWith("tests/Unit/", StringComparison.Ordinal)
                || classTraits.Contains(IntegrationTrait)
                || parts.Any(part => IsFixtureBound(part, byName, []));
            if (tests.Any(test => (classTraits.Contains(GuardTrait) || test.Traits.Contains(GuardTrait))
                    && (runsElsewhere || test.Traits.Contains(IntegrationTrait))))
            {
                misplacedGuards.Add($"{parts.First().Path}: {parts.Key.QualifiedName}");
            }

            if (readingTests.Count == 0 || runsElsewhere || classTraits.Contains(GuardTrait))
                continue;

            var missing = readingTests.Where(test => !test.Traits.Contains(GuardTrait)).ToList();
            if (missing.Count == 0)
                continue;

            var path = parts.First().Path;
            if (missing.Count == tests.Count)
                untagged.Add(new Offender(path, parts.Key.QualifiedName, null));
            else
                untagged.AddRange(missing.Select(test => new Offender(path, parts.Key.QualifiedName, test.Name)));
        }

        return new Analysis(untagged, misplacedGuards, readers, exemptHelpersThatRead, guardTests);
    }

    private static bool IsFixtureBound(ScannedType type, ILookup<string, ScannedType> byName, HashSet<string> visited) =>
        type.DeclaresFixtureBinding
        || type.BaseNames.Any(name => visited.Add(name) && byName[name].Any(@base => IsFixtureBound(@base, byName, visited)));

    /// <summary>
    /// The members of a test class that reach the checkout: those naming a reader type, and those
    /// naming a member that does. A constructor that does is <c>.ctor</c>.
    /// </summary>
    private static HashSet<string> ReadingMembers(IEnumerable<ScannedType> parts, HashSet<string> readers)
    {
        var members = parts.SelectMany(part => part.Members)
            .GroupBy(member => member.Name, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.SelectMany(member => member.Identifiers).ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);

        var reading = new HashSet<string>(StringComparer.Ordinal);
        List<string> found;
        do
        {
            found = [.. members
                .Where(member => !reading.Contains(member.Key)
                    && (member.Value.Overlaps(readers) || member.Value.Overlaps(reading)))
                .Select(member => member.Key)];
            reading.UnionWith(found);
        } while (found.Count > 0);

        return reading;
    }

    private static bool IsTestAttribute(AttributeSyntax attribute) =>
        AttributeName(attribute) is var name && (name.EndsWith("Fact", StringComparison.Ordinal) || name.EndsWith("Theory", StringComparison.Ordinal));

    private static HashSet<string> CategoryTraits(SyntaxList<AttributeListSyntax> lists) =>
        [.. lists.SelectMany(list => list.Attributes)
            .Where(attribute => AttributeName(attribute) == "Trait")
            .Select(attribute => attribute.ArgumentList?.Arguments
                .Select(argument => (argument.Expression as LiteralExpressionSyntax)?.Token.ValueText)
                .ToList())
            .Where(arguments => arguments is [ "Category", not null ])
            .Select(arguments => arguments![1]!)];

    private static string AttributeName(AttributeSyntax attribute)
    {
        var name = attribute.Name switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            var other => other.ToString(),
        };
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
    }

    private static HashSet<string> Identifiers(SyntaxNode node) =>
        [.. node.DescendantNodes().OfType<SimpleNameSyntax>().Select(name => name.Identifier.ValueText)];

    private sealed class ScannedType
    {
        public ScannedType(string path, TypeDeclarationSyntax type)
        {
            Path = path;
            Project = string.Join('/', path.Split('/').Take(3));
            Name = type.Identifier.ValueText;
            QualifiedName = string.Join('.', type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>()
                .Reverse().Select(t => t.Identifier.ValueText));
            IsTopLevel = type.Parent is not TypeDeclarationSyntax;
            Traits = CategoryTraits(type.AttributeLists);
            BaseNames = type.BaseList is null
                ? []
                : [.. type.BaseList.Types.Select(@base => @base.Type switch
                {
                    GenericNameSyntax generic => generic.Identifier.ValueText,
                    QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
                    SimpleNameSyntax simple => simple.Identifier.ValueText,
                    var other => other.ToString(),
                })];
            Identifiers = GuardTraitTests.Identifiers(type);
            DeclaresFixtureBinding =
                type.AttributeLists.SelectMany(list => list.Attributes).Any(attribute => AttributeName(attribute) == "Collection")
                || BaseNames.Any(name => name is "IClassFixture" or "ICollectionFixture");
            Tests = [.. type.Members.OfType<MethodDeclarationSyntax>()
                .Where(method => method.AttributeLists.SelectMany(list => list.Attributes).Any(IsTestAttribute))
                .Select(method => new TestMethod(method.Identifier.ValueText, CategoryTraits(method.AttributeLists)))];
            Members = [.. type.Members.SelectMany(MembersOf)];
        }

        public string Path { get; }
        public string Project { get; }
        public string Name { get; }
        public string QualifiedName { get; }
        public bool IsTopLevel { get; }
        public HashSet<string> Traits { get; }
        public IReadOnlyList<string> BaseNames { get; }
        public HashSet<string> Identifiers { get; }
        public bool DeclaresFixtureBinding { get; }
        public IReadOnlyList<TestMethod> Tests { get; }
        public IReadOnlyList<Member> Members { get; }
        public bool IsTestClass => Tests.Count > 0;

        private static IEnumerable<Member> MembersOf(MemberDeclarationSyntax member) => member switch
        {
            MethodDeclarationSyntax method => [new(method.Identifier.ValueText, GuardTraitTests.Identifiers(method))],
            PropertyDeclarationSyntax property => [new(property.Identifier.ValueText, GuardTraitTests.Identifiers(property))],
            ConstructorDeclarationSyntax constructor => [new(".ctor", GuardTraitTests.Identifiers(constructor))],
            BaseTypeDeclarationSyntax nested => [new(nested.Identifier.ValueText, GuardTraitTests.Identifiers(nested))],
            BaseFieldDeclarationSyntax field when field.Modifiers.Any(SyntaxKind.StaticKeyword) || field.Modifiers.Any(SyntaxKind.ConstKeyword) =>
                field.Declaration.Variables.Select(variable => new Member(variable.Identifier.ValueText, GuardTraitTests.Identifiers(variable))),
            // An instance field's initializer runs before every test, as the constructor does.
            BaseFieldDeclarationSyntax field => [new Member(".ctor", GuardTraitTests.Identifiers(field))],
            _ => [],
        };
    }

    private sealed record Member(string Name, HashSet<string> Identifiers);

    private sealed record TestMethod(string Name, HashSet<string> Traits);

    private sealed record Offender(string Path, string Class, string? Method)
    {
        public override string ToString() => Method is null ? $"{Path}: {Class} (every test)" : $"{Path}: {Class}.{Method}";
    }

    private sealed record Analysis(
        IReadOnlyList<Offender> Untagged,
        IReadOnlyList<string> MisplacedGuards,
        IReadOnlySet<string> ReaderTypes,
        IReadOnlySet<string> ExemptHelpersThatRead,
        int GuardTests);
}
