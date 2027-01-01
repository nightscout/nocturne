using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.TestSuite;

/// <summary>
/// Work that a test starts and does not await at once asserts nothing with FluentAssertions when a <c>.Subject</c>, a
/// <c>.Which</c> or a <c>Throw</c> stands before it. Those can leave the state of their assertion in the test's flow for
/// the next one (<see cref="HttpResponseAssertions.ShouldSucceedAsync"/>), and everything started from that flow takes
/// the same state.
/// </summary>
/// <remarks>
/// The guard does not ask whether an assertion in between has taken the state already: which one ran last is not
/// visible in every test. It follows what the work calls within one test project; the shared test projects do not
/// reference FluentAssertions. It looks for the state only in the member that starts the work, so a helper that starts
/// work for its caller asserts there with <see cref="Assert"/>, and it does not see work that a helper starts from a
/// delegate it is given.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ParallelAssertionGuardTests
{
    private static readonly HashSet<string> Starters =
        ["WhenAll", "WhenAny", "Run", "StartNew", "Invoke", "For", "ForEach", "ForAsync", "ForEachAsync"];

    private static readonly HashSet<string> StarterTypes =
        ["System.Threading.Tasks.Task", "System.Threading.Tasks.TaskFactory", "System.Threading.Tasks.Parallel"];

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
    public void EveryNameTheScanFollowsIsBound()
    {
        string.Join(Environment.NewLine, Repository.Value.Unbound).Should().BeEmpty("what an unbound call does is not checked");
    }

    [Fact]
    public void TheScanSeesWorkStartedAfterASubject()
    {
        Repository.Value.Started.Should().BeGreaterThan(10, "a scan that finds no started work passes without a check");
    }

    private const string Support = """
        using FluentAssertions;
        static class Helpers
        {
            public static async Task CheckAsync() { await Task.Yield(); true.Should().BeTrue(); }
            public static async Task CheckedAsync(this int value) { await Task.Yield(); value.Should().Be(1); }
            public static async Task ThroughAsync() => await CheckAsync();
            public static async Task QuietAsync() => await Task.Yield();
            public static int Only(int[] from) => from.Should().ContainSingle().Subject;
            public static void Refuse() { Action act = () => throw new InvalidOperationException(); act.Should().Throw<InvalidOperationException>(); }
            public static async Task<int> OnlyAsync(int[] from) { await Task.Yield(); return from.Should().ContainSingle().Subject; }
        }
        abstract class Base<T>
        {
            protected async Task CheckOwnAsync(T value) { await Task.Yield(); value.Should().NotBeNull(); }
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
    [InlineData(Subject + "await Task.Run<int>(() => { one.Should().Be(1); return one; });")]
    [InlineData(Subject + "await Task.Factory.StartNew(() => one.Should().Be(1));")]
    [InlineData(Subject + "await System.Threading.Tasks.Task\n.WhenAll(Helpers.CheckAsync(), Helpers.CheckAsync());")]
    [InlineData(Subject + "await Task.WhenAll(CheckOwnAsync(\"a\"), CheckOwnAsync(\"b\"));")]
    [InlineData("Action act = () => throw new InvalidOperationException(); act.Should().Throw<InvalidOperationException>(); await Task.WhenAll(Helpers.CheckAsync(), Helpers.CheckAsync());")]
    [InlineData("Action act = () => throw new InvalidOperationException(); act.Should().ThrowExactly<InvalidOperationException>(); await Task.WhenAll(Helpers.CheckAsync(), Helpers.CheckAsync());")]
    [InlineData(Subject + "await Task.WhenAll(one.CheckedAsync(), one.CheckedAsync());")]
    [InlineData("Helpers.Refuse(); await Task.WhenAll(Helpers.CheckAsync(), Helpers.CheckAsync());")]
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

    [Theory]
    [InlineData(Subject + "await Task.WhenAll(missing.CheckAsync());")]
    [InlineData("missing.Only([1]); await Task.WhenAll(Helpers.CheckAsync(), Helpers.CheckAsync());")]
    public void WorkThatIsNotBoundIsReported(string body)
    {
        var compilation = RepoCompilation.OfSnippet("using FluentAssertions; class C { async Task M(Missing missing) { " + body + " } }", Support);

        Find(() => compilation, [.. compilation.SyntaxTrees]).Unbound.Should().NotBeEmpty();
    }

    private static Scan Of(string body)
    {
        var compilation = RepoCompilation.OfSnippet("using FluentAssertions; class C : Base<string> { async Task M() { " + body + " } }", Support);
        compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && d.Id != "CS5001").Should().BeEmpty();
        return Find(() => compilation, [.. compilation.SyntaxTrees]);
    }

    private sealed record Scan(List<string> Offenders, List<string> Unbound, int Started)
    {
        public static Scan Of(IEnumerable<Scan> parts)
        {
            var all = parts.ToList();
            return new([.. all.SelectMany(part => part.Offenders)], [.. all.SelectMany(part => part.Unbound)], all.Sum(part => part.Started));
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
            return new([], [], 0);

        var compilation = compile();
        var unbound = new ConcurrentBag<string>();
        var checkedStarts = started.AsParallel()
            .Where(start => StartsWork(start.Call, compilation.GetSemanticModel(start.Call.SyntaxTree), working, unbound))
            .Where(start => start.Before.Any(node => LeavesState(node) || CallsSynchronousFunction(node, compilation, unbound)))
            .Select(start => (start.Call, Assertion: Assertion(start.Call, compilation, own, [], unbound)))
            .ToList();
        return new(
            [.. checkedStarts.Where(start => start.Assertion is not null)
                .Select(start => $"{At(start.Call)}: {start.Call.Expression} reaches the assertion at {At(start.Assertion!)}")
                .Order(StringComparer.Ordinal)],
            [.. unbound.Distinct().Order(StringComparer.Ordinal)],
            checkedStarts.Count);
    }

    /// <summary>
    /// The calls of a member that may start work, each with what can leave an assertion's state before it: what stands
    /// before it, and the rest of its loops.
    /// </summary>
    private static IEnumerable<(InvocationExpressionSyntax Call, List<SyntaxNode> Before)> StartsAfterState(
        MemberDeclarationSyntax member, HashSet<string?> leaving, HashSet<string?> working)
    {
        var states = member.DescendantNodes()
            .Where(node => LeavesState(node) || node is InvocationExpressionSyntax call && leaving.Contains(call.CalledName()))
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
        node is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Subject" or "Which" or "Throw" or "ThrowExactly" } access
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

    private static bool CallsSynchronousFunction(SyntaxNode node, CSharpCompilation compilation, ConcurrentBag<string> unbound)
    {
        var called = compilation.GetSemanticModel(node.SyntaxTree).BoundLoosely(node);
        if (called is null)
            unbound.Add($"{At(node)}: {node}");
        return Declarations(called).Any(IsSynchronousFunction);
    }

    private static string? NameOf(SyntaxNode function) => function switch
    {
        MethodDeclarationSyntax method => method.Identifier.ValueText,
        LocalFunctionStatementSyntax local => local.Identifier.ValueText,
        VariableDeclaratorSyntax { Parent.Parent: LocalDeclarationStatementSyntax } variable => variable.Identifier.ValueText,
        _ => null,
    };

    private static bool MayStartWork(InvocationExpressionSyntax call, HashSet<string?> working) =>
        call.CalledName() is { } called && Starters.Contains(called)
        || IsKept(call)
        && (working.Contains(call.CalledName())
            || call.DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>().Any(lambda => lambda.AsyncKeyword != default
                || lambda.DescendantNodes().Any(node => node is SimpleNameSyntax name && working.Contains(name.Identifier.ValueText))));

    private static bool StartsWork(InvocationExpressionSyntax call, SemanticModel model, HashSet<string?> working, ConcurrentBag<string> unbound)
    {
        if (model.BoundLoosely(call) is not { } called)
        {
            if (call.CalledName() is { } name && (Starters.Contains(name) || working.Contains(name)))
                unbound.Add($"{At(call)}: {call}");
            return false;
        }

        return StarterTypes.Contains(called.ContainingType?.ToDisplayString() ?? "") && Starters.Contains(called.Name)
            || IsKept(call) && model.GetTypeInfo(call).Type is { Name: "Task" or "ValueTask" };
    }

    /// <summary>Whether the task of <paramref name="call"/> is stored or passed on, and not awaited where it starts.</summary>
    private static bool IsKept(InvocationExpressionSyntax call) => Outermost(call).Parent is
        EqualsValueClauseSyntax or AssignmentExpressionSyntax or ArgumentSyntax or ExpressionElementSyntax or InitializerExpressionSyntax;

    /// <summary>The expression that still is the task of <paramref name="call"/>, behind a timeout or brackets.</summary>
    private static SyntaxNode Outermost(SyntaxNode call) => call.Parent switch
    {
        ParenthesizedExpressionSyntax brackets => Outermost(brackets),
        MemberAccessExpressionSyntax { Name.Identifier.ValueText: "WaitAsync" or "AsTask", Parent: InvocationExpressionSyntax outer } => Outermost(outer),
        _ => call,
    };

    /// <summary>The first assertion in <paramref name="node"/> or in what it calls, by way of the sources of the compilation.</summary>
    private static SyntaxNode? Assertion(SyntaxNode node, CSharpCompilation compilation, HashSet<string> own, HashSet<SyntaxNode> seen, ConcurrentBag<string> unbound)
    {
        if (!seen.Add(node))
            return null;
        if (node.DescendantNodesAndSelf().FirstOrDefault(IsAssertion) is { } found)
            return found;

        var model = compilation.GetSemanticModel(node.SyntaxTree);
        foreach (var name in node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Where(name => own.Contains(name.Identifier.ValueText)))
        {
            var symbol = model.BoundLoosely(name);
            if (symbol is null && name.Operand().Parent is InvocationExpressionSyntax)
                unbound.Add($"{At(name)}: {name}");
            if (Declarations(symbol).Select(declaration => Assertion(declaration, compilation, own, seen, unbound)).OfType<SyntaxNode>().FirstOrDefault() is { } reached)
                return reached;
        }

        return null;
    }

    private static IEnumerable<SyntaxNode> Declarations(ISymbol? symbol) => symbol switch
    {
        IMethodSymbol method => method.DeclaringSyntaxReferences.Select(part => part.GetSyntax()),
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
