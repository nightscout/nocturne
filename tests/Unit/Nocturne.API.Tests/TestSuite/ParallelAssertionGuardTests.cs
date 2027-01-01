using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.TestSuite;

/// <summary>
/// Work that a test starts and does not await at once asserts nothing with FluentAssertions when a <c>.Subject</c> or
/// <c>.Which</c> stands before it. Those two leave the state of their assertion in the test's flow for the next one
/// (<see cref="HttpResponseAssertions"/>), and everything started from that flow takes the same state.
/// </summary>
/// <remarks>
/// The guard does not ask whether an assertion in between has taken the state already: which one ran last is not
/// visible in every test, and work that runs beside the test can return its answer for the test to assert. It follows
/// the calls within one test project, and the shared test projects do not reference FluentAssertions.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ParallelAssertionGuardTests
{
    private static readonly HashSet<string> Starters =
    [
        "Task.WhenAll", "Task.WhenAny", "Task.Run", "Task.Factory.StartNew",
        "Parallel.Invoke", "Parallel.For", "Parallel.ForEach", "Parallel.ForAsync", "Parallel.ForEachAsync",
    ];

    private static readonly Lazy<Scan> Repository = new(() => Scan.Of(
        RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, "tests"), "*.csproj")
            .Select(project => Path.GetRelativePath(RepoTree.Root, Path.GetDirectoryName(project)!).Replace('\\', '/'))
            .Select(project => Find(
                () => RepoCompilation.Under(project), [.. RepoSources.Under(project).Select(source => source.Tree)]))));

    [Fact]
    public void NoWorkBesideATestAssertsWithTheStateOfAnEarlierAssertion()
    {
        string.Join(Environment.NewLine, Repository.Value.Offenders).Should().BeEmpty(
            "two flows then write to the state of one assertion, and one can fail although its value is right; check an " +
            "answer with ShouldSucceedAsync, or return the value and assert it in the test");
    }

    [Fact]
    public void TheScanSeesWorkStartedAfterASubject()
    {
        Repository.Value.Started.Should().BeGreaterThan(500, "a scan that finds no started work passes without a check");
    }

    private const string Support = """
        using FluentAssertions;
        static class Helpers
        {
            public static async Task CheckAsync() { await Task.Yield(); true.Should().BeTrue(); }
            public static async Task ThroughAsync() => await CheckAsync();
            public static async Task QuietAsync() => await Task.Yield();
            public static int Only(int[] from) => from.Should().ContainSingle().Subject;
            public static async Task<int> OnlyAsync(int[] from) { await Task.Yield(); return from.Should().ContainSingle().Subject; }
        }
        """;

    private const string Subject = "var one = new[] { 1 }.Should().ContainSingle().Subject;";

    [Theory]
    [InlineData(Subject + "await Task.WhenAll(Helpers.CheckAsync(), Helpers.QuietAsync());")]
    [InlineData(Subject + "await Task.WhenAll(Helpers.ThroughAsync(), Helpers.ThroughAsync());")]
    [InlineData(Subject + "await Task.WhenAll(new[] { 1, 2 }.Select(async _ => { await Task.Yield(); one.Should().Be(1); }));")]
    [InlineData(Subject + "await Task.WhenAll(new[] { 1, 2 }.Select(Each)); Task Each(int _) => Helpers.CheckAsync();")]
    [InlineData(Subject + "var check = () => Helpers.CheckAsync(); await Task.WhenAll(check(), check());")]
    [InlineData(Subject + "var checks = new[] { 1, 2 }.Select(async _ => { await Task.Yield(); one.Should().Be(1); }); await Task.WhenAll(checks);")]
    [InlineData(Subject + "var held = Helpers.CheckAsync(); await Helpers.QuietAsync(); await held;")]
    [InlineData(Subject + "var held = Helpers.CheckAsync().WaitAsync(TimeSpan.FromSeconds(1)); await held;")]
    [InlineData(Subject + "Task held; held = Helpers.CheckAsync(); await held;")]
    [InlineData(Subject + "var all = new List<Task>(); all.Add(Helpers.CheckAsync()); await Task.WhenAll(all);")]
    [InlineData(Subject + "await Task.Run(() => one.Should().Be(1));")]
    [InlineData(Subject + "Parallel.For(0, 2, _ => one.Should().Be(1));")]
    [InlineData("var one = new[] { 1 }.Should().ContainSingle().Which; await Task.WhenAll(Helpers.CheckAsync(), Helpers.CheckAsync());")]
    [InlineData("var one = Helpers.Only([1]); await Task.WhenAll(Helpers.CheckAsync(), Helpers.CheckAsync());")]
    [InlineData("for (var i = 0; i < 2; i++) { await Task.WhenAll(Helpers.CheckAsync(), Helpers.CheckAsync()); " + Subject + " }")]
    public void WorkThatAssertsAfterASubjectIsFound(string body) => Of(body).Offenders.Should().NotBeEmpty();

    [Theory]
    [InlineData(Subject + "await Task.WhenAll(Helpers.QuietAsync(), Helpers.QuietAsync());")]
    [InlineData(Subject + "await Helpers.CheckAsync(); await Helpers.CheckAsync().WaitAsync(TimeSpan.FromSeconds(1));")]
    [InlineData("await Task.WhenAll(Helpers.CheckAsync(), Helpers.CheckAsync());" + Subject)]
    [InlineData("var one = await Helpers.OnlyAsync([1]); await Task.WhenAll(Helpers.CheckAsync(), Helpers.CheckAsync());")]
    [InlineData(Subject + "var two = Helpers.Only([2]); var three = await Helpers.OnlyAsync([3]); await Task.Run(() => two + three);")]
    [InlineData("var one = new { Subject = 1 }.Subject; await Task.WhenAll(Helpers.CheckAsync(), Helpers.CheckAsync());")]
    public void OtherWorkIsNot(string body) => Of(body).Offenders.Should().BeEmpty();

    private static Scan Of(string body)
    {
        var compilation = RepoCompilation.OfSnippet("using FluentAssertions; class C { async Task M() { " + body + " } }", Support);
        compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && d.Id != "CS5001").Should().BeEmpty();
        return Find(() => compilation, [.. compilation.SyntaxTrees]);
    }

    private sealed record Scan(List<string> Offenders, int Started)
    {
        public static Scan Of(IEnumerable<Scan> parts)
        {
            var all = parts.ToList();
            return new([.. all.SelectMany(part => part.Offenders)], all.Sum(part => part.Started));
        }
    }

    private static Scan Find(Func<CSharpCompilation> compile, IReadOnlyList<SyntaxTree> trees)
    {
        var functions = trees.AsParallel()
            .SelectMany(tree => tree.GetRoot().DescendantNodes().Where(node => NameOf(node) is not null)).ToList();
        var leaving = functions.Where(node => IsSynchronousFunction(node) && node.DescendantNodes().Any(LeavesState))
            .Select(NameOf).ToHashSet(StringComparer.Ordinal);
        var working = functions.Where(MayReturnWork).Select(NameOf).ToHashSet(StringComparer.Ordinal);
        var own = functions.Select(node => NameOf(node)!).ToHashSet(StringComparer.Ordinal);
        var started = trees.AsParallel()
            .SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<MemberDeclarationSyntax>())
            .Where(member => member is not BaseTypeDeclarationSyntax and not BaseNamespaceDeclarationSyntax)
            .SelectMany(member => StartsAfterState(member, leaving, working))
            .ToList();
        if (started.Count == 0)
            return new([], 0);

        var compilation = compile();
        var offenders = started.AsParallel().Select(start =>
        {
            var model = compilation.GetSemanticModel(start.Call.SyntaxTree);
            return StartsWork(start.Call, model)
                && start.Before.Any(node => LeavesState(node) || CallsSynchronousFunction(node, model))
                && Assertion(start.Call, compilation, own, []) is { } assertion
                    ? $"{At(start.Call)}: {start.Call.Expression} reaches the assertion at {At(assertion)}"
                    : null;
        });
        return new([.. offenders.OfType<string>().Order(StringComparer.Ordinal)], started.Count);
    }

    /// <summary>
    /// The calls of a member that may start work, each with what can leave an assertion's state before it: what stands
    /// before it, and the rest of its loops.
    /// </summary>
    private static IEnumerable<(InvocationExpressionSyntax Call, List<SyntaxNode> Before)> StartsAfterState(
        MemberDeclarationSyntax member, HashSet<string?> leaving, HashSet<string?> working)
    {
        var states = member.DescendantNodes()
            .Where(node => LeavesState(node) || node is InvocationExpressionSyntax call && leaving.Contains(CalledName(call)))
            .ToList();
        return states.Count == 0
            ? []
            : member.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(call => MayStartWork(call, working))
                .Select(call =>
                {
                    var end = call.Ancestors().TakeWhile(node => node != member).LastOrDefault(IsLoop)?.Span.End ?? call.SpanStart;
                    return (Call: call, Before: states.Where(node => node.SpanStart < end && !call.Span.Contains(node.Span)).ToList());
                })
                .Where(start => start.Before.Count > 0);
    }

    private static bool IsLoop(SyntaxNode node) =>
        node is ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax;

    private static bool LeavesState(SyntaxNode node) =>
        node is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Subject" or "Which" } access
        && access.Expression.DescendantNodesAndSelf().Any(IsAssertion);

    private static bool IsAssertion(SyntaxNode node) =>
        node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Should" } };

    private static bool IsSynchronousFunction(SyntaxNode node) => node switch
    {
        MethodDeclarationSyntax method => !method.Modifiers.Any(SyntaxKind.AsyncKeyword),
        LocalFunctionStatementSyntax local => !local.Modifiers.Any(SyntaxKind.AsyncKeyword),
        _ => false,
    };

    /// <summary>By spelling, so that only few calls need a semantic model. What a local holds is not spelled.</summary>
    private static bool MayReturnWork(SyntaxNode node) => node switch
    {
        MethodDeclarationSyntax method => method.ReturnType.ToString().Contains("Task", StringComparison.Ordinal),
        LocalFunctionStatementSyntax local => local.ReturnType.ToString().Contains("Task", StringComparison.Ordinal),
        _ => true,
    };

    private static bool CallsSynchronousFunction(SyntaxNode node, SemanticModel model) =>
        Declarations(model.GetSymbolInfo(node).Symbol).Any(IsSynchronousFunction);

    private static string? NameOf(SyntaxNode function) => function switch
    {
        MethodDeclarationSyntax method => method.Identifier.ValueText,
        LocalFunctionStatementSyntax local => local.Identifier.ValueText,
        VariableDeclaratorSyntax { Parent.Parent: LocalDeclarationStatementSyntax } variable => variable.Identifier.ValueText,
        _ => null,
    };

    private static string CalledName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => "",
    };

    private static bool IsStarter(InvocationExpressionSyntax call) =>
        call.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax or MemberAccessExpressionSyntax } access
        && Starters.Contains(access.ToString());

    private static bool MayStartWork(InvocationExpressionSyntax call, HashSet<string?> working) =>
        IsStarter(call)
        || Outermost(call).Parent is EqualsValueClauseSyntax or AssignmentExpressionSyntax or ArgumentSyntax
            or ExpressionElementSyntax or InitializerExpressionSyntax
        && (working.Contains(CalledName(call))
            || call.DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>().Any(lambda => lambda.AsyncKeyword != default
                || lambda.DescendantNodes().Any(node => node is SimpleNameSyntax name && working.Contains(name.Identifier.ValueText))));

    private static bool StartsWork(InvocationExpressionSyntax call, SemanticModel model) =>
        IsStarter(call) || model.GetTypeInfo(call).Type is { Name: "Task" or "ValueTask" };

    /// <summary>The expression that still is the task of <paramref name="call"/>, behind a timeout or brackets.</summary>
    private static SyntaxNode Outermost(SyntaxNode call) => call.Parent switch
    {
        ParenthesizedExpressionSyntax brackets => Outermost(brackets),
        MemberAccessExpressionSyntax { Name.Identifier.ValueText: "WaitAsync" or "AsTask", Parent: InvocationExpressionSyntax outer } => Outermost(outer),
        _ => call,
    };

    /// <summary>The first assertion in <paramref name="node"/> or in what it calls, by way of the sources of the compilation.</summary>
    private static SyntaxNode? Assertion(SyntaxNode node, CSharpCompilation compilation, HashSet<string> own, HashSet<SyntaxNode> seen)
    {
        if (!seen.Add(node))
            return null;
        if (node.DescendantNodesAndSelf().FirstOrDefault(IsAssertion) is { } found)
            return found;

        var model = compilation.GetSemanticModel(node.SyntaxTree);
        return node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()
            .Where(name => own.Contains(name.Identifier.ValueText))
            .SelectMany(name => Declarations(model.GetSymbolInfo(name).Symbol))
            .Select(declaration => Assertion(declaration, compilation, own, seen))
            .FirstOrDefault(reached => reached is not null);
    }

    private static IEnumerable<SyntaxNode> Declarations(ISymbol? symbol) => symbol switch
    {
        IMethodSymbol method => (method.ReducedFrom ?? method.OriginalDefinition).DeclaringSyntaxReferences.Select(part => part.GetSyntax()),
        ILocalSymbol local when HoldsWork(local.Type) => local.DeclaringSyntaxReferences.Select(part => part.GetSyntax()).OfType<VariableDeclaratorSyntax>(),
        _ => [],
    };

    /// <summary>A delegate, a task, or a collection of them. What another local holds was computed before the work starts.</summary>
    private static bool HoldsWork(ITypeSymbol type) => type switch
    {
        { TypeKind: TypeKind.Delegate } or { Name: "Task" or "ValueTask" } => true,
        IArrayTypeSymbol array => HoldsWork(array.ElementType),
        INamedTypeSymbol named => named.TypeArguments.Any(HoldsWork),
        _ => false,
    };

    private static string At(SyntaxNode node) => $"{node.SyntaxTree.FilePath}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
}
