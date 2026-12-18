using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A catch outside the connectors that survives anything but the caller's cancellation names that
/// filter, <see cref="CallerCancellation.IsNot"/>, and one that takes a timeout names
/// <see cref="CallerCancellation.IsTimeout"/>. The hand-written
/// <c>ex is not OperationCanceledException || !ct.IsCancellationRequested</c> says nothing of whether
/// the catch means to take defects too, and each copy can drift from the rule. A bare
/// <c>catch (Exception) when (!ct.IsCancellationRequested)</c> is a different rule that reads like the
/// same one: a fault after cancellation escapes it. It stays only where that is meant, with its reason.
/// So is a live-token gate over a list of failures (<c>ex is HttpRequestException or OperationCanceledException
/// &amp;&amp; !ct.IsCancellationRequested</c>): C# applies the gate to every type in the list, so it is not the
/// timeout rule and the scan leaves it alone.
/// The connectors have their own guard, <c>ConnectorCatchFilterRuleTests</c>.
/// </summary>
/// <remarks>
/// The scan reads bound expressions, so a cancellation type, a token or <c>IsTimeout</c> counts however it is spelt
/// (an alias, <c>using static</c>, <c>global::</c>), a catch with no type is a catch-all, and a type or member of the
/// same name elsewhere does not count. The hand-written test counts in any expression, a helper's body included, as
/// the operand next to the other in one <c>||</c> or <c>&amp;&amp;</c> chain, parentheses aside; the catch-all is a catch
/// whose whole filter is the live token. A test split across locals is not seen.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class CallerCancellationFilterRuleTests
{
    private const string ConnectorsTree = "src/Connectors/";

    private const string RuleReason = "the rule itself, the one place the two are composed";

    private const string OperationCanceled = "System.OperationCanceledException";

    private const string TaskCanceled = "System.Threading.Tasks.TaskCanceledException";

    private sealed record Allowed(string File, int Count, string Reason);

    private sealed record Scan(int HandWritten, int LiveTokenCatchAll, List<string> Unbound);

    /// <summary>The members every hand-written test reads, spelt whatever spells their types: a file without one holds none.</summary>
    private static readonly string[] TestNames = ["IsCancellationRequested", "IsTimeout"];

    private static readonly Allowed[] Unnamed =
    [
        new("src/Core/Nocturne.Core.Models/CallerCancellation.cs", 2, RuleReason),
    ];

    private static readonly Allowed[] FaultAfterCancellationEscapes =
    [
        new("src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/DeduplicationAdmin.cs", 1,
            "a fault while the job stops is not recorded as the run failing"),
    ];

    private static readonly Lazy<Dictionary<string, Scan>> Scans = new(() =>
    {
        var compilation = RepoCompilation.Under("src");
        return RepoSources.Src
            .Where(file => !file.Path.StartsWith(ConnectorsTree, StringComparison.Ordinal))
            .ToDictionary(file => file.Path, file => ScanOf(compilation, file.Tree));
    });

    [Fact]
    public void TheScanBindsEveryCatchFilter()
    {
        Scans.Value.Values.SelectMany(scan => scan.Unbound).Should().BeEmpty("a filter the scan cannot bind may hold either rule");
    }

    [Fact]
    public void NoCatchOutsideTheConnectorsWritesTheNotCallerCancellationFilterByHandOutsideTheAllowlist()
    {
        Verify(
            scan => scan.HandWritten, Unnamed,
            "a catch that survives anything but the caller's cancellation uses CallerCancellation.IsNot, and one that takes a timeout uses CallerCancellation.IsTimeout");
    }

    [Fact]
    public void NoCatchAllOutsideTheConnectorsLetsAFaultAfterCancellationEscapeOutsideTheAllowlist()
    {
        Verify(
            scan => scan.LiveTokenCatchAll, FaultAfterCancellationEscapes,
            "a catch-all that takes any exception only while the token is live uses CallerCancellation.IsNot, or is listed with the reason a fault after cancellation must escape");
    }

    private static void Verify(Func<Scan, int> offence, Allowed[] allowlist, string rule)
    {
        var found = Scans.Value
            .Select(scan => (File: scan.Key, Count: offence(scan.Value)))
            .Where(scan => scan.Count > 0)
            .ToDictionary(scan => scan.File, scan => scan.Count);

        found
            .Where(f => allowlist.All(a => a.File != f.Key))
            .Select(f => $"{f.Key}: {f.Value}")
            .Should().BeEmpty(rule);

        foreach (var allowed in allowlist)
        {
            found.GetValueOrDefault(allowed.File).Should().Be(allowed.Count,
                $"the allowlist entry for {allowed.File} ({allowed.Reason}) names its count, " +
                "and the change that names its filter must remove the entry along with the catches");
        }
    }

    [Theory]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception failure) when (failure is not OperationCanceledException || !stoppingToken.IsCancellationRequested)")]
    [InlineData("catch (Exception e) when (e is not OperationCanceledException || !_cts.Token.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (\n    ex is not OperationCanceledException\n    || !cancellationToken.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is not InvalidOperationException\n    && (ex is not OperationCanceledException ||\n        !ct.IsCancellationRequested))")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested || ex is not OperationCanceledException)")]
    [InlineData("catch (Exception ex) when ((ex is not OperationCanceledException) || !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is not System.OperationCanceledException || !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!(ex is OperationCanceledException) || !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested || !(ex is OperationCanceledException))")]
    [InlineData("catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))")]
    [InlineData("catch (Exception ex) when (!(ct.IsCancellationRequested && ex is OperationCanceledException))")]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException || CallerCancellation.IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException || IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsTimeout(ex, ct) || ex is not OperationCanceledException)")]
    [InlineData("catch (Exception ex) when (IsTimeout(ex, ct) || ex is not OperationCanceledException)")]
    [InlineData("catch (Exception ex) when (ex is OperationCanceledException && !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is System.OperationCanceledException && !_cts.Token.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException)")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested && ex is TaskCanceledException)")]
    [InlineData("catch (Exception ex) when (ex is HttpRequestException or JsonException\n    || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))")]
    public void TheScanSeesEachHandWrittenSpelling(string filter) =>
        Snippet(filter).HandWritten.Should().Be(1);

    [Theory]
    [InlineData("using OCE = System.OperationCanceledException;", "catch (Exception ex) when (ex is not OCE || !ct.IsCancellationRequested)")]
    [InlineData("", "catch (Exception ex) when (ex is not global::System.OperationCanceledException || !ct.IsCancellationRequested)")]
    [InlineData("", "catch (Exception ex) when (ex is not OperationCanceledException || !holder.Token.IsCancellationRequested)")]
    [InlineData("using CC = Nocturne.Core.Models.CallerCancellation;", "catch (Exception ex) when (ex is not OperationCanceledException || CC.IsTimeout(ex, ct))")]
    [InlineData("using TCE = System.Threading.Tasks.TaskCanceledException;", "catch (Exception ex) when (ex is TCE && !ct.IsCancellationRequested)")]
    public void TheScanSeesAHandWrittenFilterTheNameMatchMissed(string usings, string filter) =>
        Snippet(filter, usings).HandWritten.Should().Be(1);

    [Theory]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))")]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException)")]
    [InlineData("catch (OperationCanceledException) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (OperationCanceledException) when (ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is OperationCanceledException && ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is TaskCanceledException && ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is HttpRequestException or JsonException || CallerCancellation.IsTimeout(ex, ct))")]
    [InlineData("catch (TaskCanceledException) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !jobToken.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is OperationCanceledException or TimeoutException && !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or TimeoutException)")]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is not InvalidOperationException)")]
    public void TheScanLeavesTheLegitimateSpellingsAlone(string filter) =>
        Snippet(filter).HandWritten.Should().Be(0);

    [Theory]
    [InlineData("catch (Exception ex) when (ex is not Other.OperationCanceledException || !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException || other.IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException || !other.IsCancellationRequested)")]
    public void TheScanLeavesATypeOrMemberOfTheSameNameElsewhereAlone(string filter) =>
        Snippet(filter).HandWritten.Should().Be(0);

    [Theory]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (Exception) when (!stoppingToken.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!_cts.Token.IsCancellationRequested)")]
    [InlineData("catch (System.Exception ex) when (\n    !ct.IsCancellationRequested)")]
    public void TheScanSeesEachCatchAllOfALiveToken(string filter) =>
        Snippet(filter).LiveTokenCatchAll.Should().Be(1);

    [Theory]
    [InlineData("using E = System.Exception;", "catch (E) when (!ct.IsCancellationRequested)")]
    [InlineData("", "catch (global::System.Exception ex) when (!ct.IsCancellationRequested)")]
    [InlineData("", "catch when (!ct.IsCancellationRequested)")]
    [InlineData("", "catch (Exception) when ((!ct.IsCancellationRequested))")]
    public void TheScanSeesACatchAllTheNameMatchMissed(string usings, string filter) =>
        Snippet(filter, usings).LiveTokenCatchAll.Should().Be(1);

    [Theory]
    [InlineData("catch (OperationCanceledException) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))")]
    [InlineData("catch (Exception ex) when (ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException)")]
    [InlineData("catch (InvalidOperationException ex) when (!ct.IsCancellationRequested)")]
    public void TheScanLeavesOtherCatchesOfALiveTokenAlone(string filter) =>
        Snippet(filter).LiveTokenCatchAll.Should().Be(0);

    [Fact]
    public void AFilterTheScanCannotBindIsReported() =>
        Snippet("catch (Exception ex) when (ex is not Missing || !ct.IsCancellationRequested)").Unbound.Should().ContainSingle();

    private const string Support = """
        global using System.Text.Json;
        global using Nocturne.Core.Models;
        global using static Nocturne.Core.Models.CallerCancellation;

        namespace Other { class OperationCanceledException : System.Exception { } }

        class Holder { public CancellationToken Token => default; }

        class Lookalike { public bool IsTimeout(Exception ex, CancellationToken ct) => false; public bool IsCancellationRequested => false; }
        """;

    private static Scan Snippet(string filter, string usings = "")
    {
        var compilation = RepoCompilation.OfSnippet(
            usings + "\nclass C { void M(CancellationToken ct, CancellationToken stoppingToken, CancellationToken cancellationToken, "
            + "CancellationToken jobToken, CancellationTokenSource _cts, Holder holder, Lookalike other) { try { } " + filter + " { } } }",
            Support);
        return ScanOf(compilation, RepoCompilation.SnippetTree(compilation));
    }

    private static Scan ScanOf(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var root = tree.GetRoot();
        var unbound = new List<string>();
        var handWritten = 0;
        var liveTokenCatchAll = 0;

        if (TestNames.Any(name => root.ToFullString().Contains(name, StringComparison.Ordinal)))
        {
            foreach (var test in root.DescendantNodes().OfType<ExpressionSyntax>()
                         .Where(node => node.Kind() is SyntaxKind.LogicalOrExpression or SyntaxKind.LogicalAndExpression or SyntaxKind.LogicalNotExpression))
            {
                if (test.Parent is not (BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or ParenthesizedExpressionSyntax))
                    unbound.AddRange(compilation.Unresolved(tree, test.Span));
                if (model.GetOperation(test) is { } operation && IsHandWritten(operation))
                    handWritten++;
            }
        }

        foreach (var clause in root.DescendantNodes().OfType<CatchClauseSyntax>().Where(clause => clause.Filter is not null))
        {
            var clauseUnbound = compilation.Unresolved(tree, clause.Filter!.Span)
                .Concat(clause.Declaration is { } declaration ? compilation.Unresolved(tree, declaration.Span) : [])
                .ToList();
            unbound.AddRange(clauseUnbound);

            var catchesAll = clause.Declaration is null || model.GetTypeInfo(clause.Declaration.Type).Type?.ToDisplayString() == "System.Exception";
            if (clauseUnbound.Count == 0 && catchesAll
                && model.GetOperation(Unparenthesized(clause.Filter.FilterExpression)) is { } filter && IsTokenLive(filter))
                liveTokenCatchAll++;
        }

        return new Scan(handWritten, liveTokenCatchAll, [.. unbound.Distinct()]);
    }

    /// <summary>
    /// A test that the exception is not the caller's cancellation beside a live token or a timeout in an <c>||</c>
    /// chain, its negation, or a cancellation type beside a live token in an <c>&amp;&amp;</c> chain.
    /// </summary>
    private static bool IsHandWritten(IOperation operation) => operation switch
    {
        IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } disjunction =>
            Either(Rightmost(disjunction.LeftOperand, BinaryOperatorKind.ConditionalOr), Leftmost(disjunction.RightOperand, BinaryOperatorKind.ConditionalOr),
                (a, b) => IsNotCancelled(a) && (IsTokenLive(b) || IsTimeout(b))),
        IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } conjunction =>
            Either(Rightmost(conjunction.LeftOperand, BinaryOperatorKind.ConditionalAnd), Leftmost(conjunction.RightOperand, BinaryOperatorKind.ConditionalAnd),
                (a, b) => IsCancelled(a, taskCanceled: true) && IsTokenLive(b)),
        IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, Operand: IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } both } =>
            Either(both.LeftOperand, both.RightOperand, (a, b) => IsCancelled(a, taskCanceled: false) && IsTokenCancelled(b)),
        _ => false,
    };

    private static ExpressionSyntax Unparenthesized(ExpressionSyntax expression) =>
        expression is ParenthesizedExpressionSyntax parenthesized ? Unparenthesized(parenthesized.Expression) : expression;

    private static bool Either(IOperation a, IOperation b, Func<IOperation, IOperation, bool> pair) => pair(a, b) || pair(b, a);

    private static IOperation Rightmost(IOperation operation, BinaryOperatorKind kind) =>
        operation is IBinaryOperation binary && binary.OperatorKind == kind ? Rightmost(binary.RightOperand, kind) : operation;

    private static IOperation Leftmost(IOperation operation, BinaryOperatorKind kind) =>
        operation is IBinaryOperation binary && binary.OperatorKind == kind ? Leftmost(binary.LeftOperand, kind) : operation;

    private static bool IsNotCancelled(IOperation operation) => operation switch
    {
        IIsPatternOperation { Pattern: INegatedPatternOperation { Pattern: var pattern } } => IsCancelledPattern(pattern, taskCanceled: false, alternatives: false),
        IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, Operand: var operand } => IsCancelled(operand, taskCanceled: false),
        _ => false,
    };

    /// <summary>
    /// <c>x is OperationCanceledException</c>, or with <paramref name="taskCanceled"/> any of it and
    /// <c>TaskCanceledException</c> joined by <c>or</c>.
    /// </summary>
    private static bool IsCancelled(IOperation operation, bool taskCanceled) => operation switch
    {
        IIsTypeOperation isType => IsCancellation(isType.TypeOperand, taskCanceled),
        IIsPatternOperation isPattern => IsCancelledPattern(isPattern.Pattern, taskCanceled, alternatives: taskCanceled),
        _ => false,
    };

    private static bool IsCancelledPattern(IPatternOperation pattern, bool taskCanceled, bool alternatives) => pattern switch
    {
        ITypePatternOperation type => IsCancellation(type.MatchedType, taskCanceled),
        IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.Or } alternative when alternatives =>
            IsCancelledPattern(alternative.LeftPattern, taskCanceled, alternatives) && IsCancelledPattern(alternative.RightPattern, taskCanceled, alternatives),
        _ => false,
    };

    private static bool IsCancellation(ITypeSymbol type, bool taskCanceled) =>
        type.ToDisplayString() is var name && (name == OperationCanceled || (taskCanceled && name == TaskCanceled));

    private static bool IsTokenLive(IOperation operation) =>
        operation is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, Operand: var operand } && IsTokenCancelled(operand);

    private static bool IsTokenCancelled(IOperation operation) =>
        operation is IPropertyReferenceOperation { Property: var property }
        && (property.IsMember("System.Threading.CancellationToken", "IsCancellationRequested")
            || property.IsMember("System.Threading.CancellationTokenSource", "IsCancellationRequested"));

    private static bool IsTimeout(IOperation operation) =>
        operation is IInvocationOperation { TargetMethod: var method } && method.IsMember("Nocturne.Core.Models.CallerCancellation", "IsTimeout");
}
