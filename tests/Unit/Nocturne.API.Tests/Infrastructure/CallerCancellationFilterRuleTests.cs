using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Core.Models;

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
/// A scan of the bound sources, which reflection cannot see. The offence is a pair of adjacent operands of
/// one <c>||</c> or <c>&amp;&amp;</c>, wherever it is written, read by what the model binds them to: an <c>is</c>
/// test of <see cref="OperationCanceledException"/> or <see cref="TaskCanceledException"/> however the type is
/// spelt, a <c>CancellationToken.IsCancellationRequested</c> read, a call of
/// <see cref="CallerCancellation.IsTimeout"/>. The scan fails on one of those names it cannot bind.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class CallerCancellationFilterRuleTests
{
    private const string ConnectorsTree = "src/Connectors/";

    private const string RuleReason = "the rule itself, the one place the two are composed";

    private sealed record Allowed(string File, int Count, string Reason);

    private static readonly Allowed[] Unnamed =
    [
        new("src/Core/Nocturne.Core.Models/CallerCancellation.cs", 2, RuleReason),
    ];

    private static readonly Allowed[] FaultAfterCancellationEscapes =
    [
        new("src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/DeduplicationAdmin.cs", 1,
            "a fault while the job stops is not recorded as the run failing"),
    ];

    private const string CancelledName = "System.OperationCanceledException";

    private static readonly string[] CancelledNames = [CancelledName, "System.Threading.Tasks.TaskCanceledException"];

    private static readonly string[] Spellings =
        ["IsCancellationRequested", "IsTimeout", "OperationCanceledException", "TaskCanceledException"];

    private const string Usings = "using System.Text.Json;\nusing Nocturne.Core.Models;\nusing static Nocturne.Core.Models.CallerCancellation;\n";

    private const string Members = "CancellationToken ct, cancellationToken, stoppingToken, jobToken; CancellationTokenSource _cts = new(); ";

    private sealed record Offences(int HandWritten, int CatchAll);

    private sealed record Scan(Offences Offences, IReadOnlyList<string> Unbound);

    private sealed record Scanned(IReadOnlyDictionary<string, Offences> Files, IReadOnlyList<string> Unbound);

    private static readonly Lazy<Scanned> Repository = new(ScanSources);

    [Fact]
    public void NoCatchOutsideTheConnectorsWritesTheNotCallerCancellationFilterByHandOutsideTheAllowlist()
    {
        Verify(
            offences => offences.HandWritten, Unnamed,
            "a catch that survives anything but the caller's cancellation uses CallerCancellation.IsNot, and one that takes a timeout uses CallerCancellation.IsTimeout");
    }

    [Fact]
    public void NoCatchAllOutsideTheConnectorsLetsAFaultAfterCancellationEscapeOutsideTheAllowlist()
    {
        Verify(
            offences => offences.CatchAll, FaultAfterCancellationEscapes,
            "a catch-all that takes any exception only while the token is live uses CallerCancellation.IsNot, or is listed with the reason a fault after cancellation must escape");
    }

    private static void Verify(Func<Offences, int> offence, Allowed[] allowlist, string rule)
    {
        var found = Repository.Value.Files
            .Where(file => offence(file.Value) > 0)
            .ToDictionary(file => file.Key, file => offence(file.Value));

        Repository.Value.Unbound.Should().BeEmpty("a name the scan cannot bind proves nothing about the filter it is in");

        var unlisted = found
            .Where(f => allowlist.All(a => a.File != f.Key))
            .Select(f => $"{f.Key}: {f.Value}")
            .ToList();

        unlisted.Should().BeEmpty(rule);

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
    public void TheScanSeesEachHandWrittenSpelling(string filter)
    {
        var scan = ScanSnippet(Wrap(filter));

        scan.Unbound.Should().BeEmpty();
        scan.Offences.HandWritten.Should().Be(1);
    }

    [Theory]
    [InlineData("using Cancelled = System.OperationCanceledException;\nclass C { " + Members + "void M(Exception ex) { try { } catch (Exception e) when (e is not Cancelled || !ct.IsCancellationRequested) { } } }", 1)]
    [InlineData("using Cancelled = System.Threading.Tasks.TaskCanceledException;\nclass C { " + Members + "void M(Exception ex) { try { } catch (Exception e) when (e is Cancelled && !ct.IsCancellationRequested) { } } }", 1)]
    [InlineData("using Live = System.Threading.CancellationToken;\nclass C { Live ct; void M() { try { } catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { } } }", 1)]
    [InlineData("class C { " + Members + "bool M(Exception e) => e is not OperationCanceledException || !ct.IsCancellationRequested; }", 1)]
    [InlineData("namespace Mine { class OperationCanceledException : Exception { } class C { " + Members + "bool M(Exception e) => e is not OperationCanceledException || !ct.IsCancellationRequested; } }", 0)]
    [InlineData("class Flag { public bool IsCancellationRequested; }\nclass C { Flag flag = new(); bool M(Exception e) => e is not OperationCanceledException || !flag.IsCancellationRequested; }", 0)]
    [InlineData("class Timeouts { public static bool IsTimeout(Exception e, CancellationToken t) => false; }\nclass C { " + Members + "bool M(Exception e) => e is not OperationCanceledException || Timeouts.IsTimeout(e, ct); }", 0)]
    public void TheScanSeesASpellingTheTextMissedAndLeavesAFalseFriendAlone(string source, int expected)
    {
        var scan = ScanSnippet(source);

        scan.Unbound.Should().BeEmpty();
        scan.Offences.HandWritten.Should().Be(expected);
    }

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
    public void TheScanLeavesTheLegitimateSpellingsAlone(string filter)
    {
        var scan = ScanSnippet(Wrap(filter));

        scan.Unbound.Should().BeEmpty();
        scan.Offences.HandWritten.Should().Be(0);
    }

    [Theory]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (Exception) when (!stoppingToken.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!_cts.Token.IsCancellationRequested)")]
    [InlineData("catch (System.Exception ex) when (\n    !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when ((!ct.IsCancellationRequested))")]
    public void TheScanSeesEachCatchAllOfALiveToken(string filter)
    {
        var scan = ScanSnippet(Wrap(filter));

        scan.Unbound.Should().BeEmpty();
        scan.Offences.CatchAll.Should().Be(1);
    }

    [Theory]
    [InlineData("using Anything = System.Exception;\nclass C { " + Members + "void M() { try { } catch (Anything e) when (!ct.IsCancellationRequested) { } } }", 1)]
    [InlineData("namespace Mine { class Exception : System.Exception { } class C { " + Members + "void M() { try { } catch (Exception e) when (!ct.IsCancellationRequested) { } } } }", 0)]
    public void TheScanReadsTheCaughtTypeNotItsSpelling(string source, int expected)
    {
        var scan = ScanSnippet(source);

        scan.Unbound.Should().BeEmpty();
        scan.Offences.CatchAll.Should().Be(expected);
    }

    [Theory]
    [InlineData("catch (OperationCanceledException) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))")]
    [InlineData("catch (Exception ex) when (ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException)")]
    [InlineData("catch (InvalidOperationException ex) when (!ct.IsCancellationRequested)")]
    public void TheScanLeavesOtherCatchesOfALiveTokenAlone(string filter)
    {
        var scan = ScanSnippet(Wrap(filter));

        scan.Unbound.Should().BeEmpty();
        scan.Offences.CatchAll.Should().Be(0);
    }

    [Fact]
    public void TheScanReportsACancellationNameItCannotBind()
    {
        ScanSnippet("class C { bool M(Exception e, Missing m) => e is not OperationCanceledException || !m.IsCancellationRequested; }")
            .Unbound.Should().NotBeEmpty();
    }

    private static string Wrap(string filter) =>
        Usings + $"class C {{ {Members}void M() {{ try {{ }} {filter} {{ }} }} }}";

    private static Scan ScanSnippet(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source);
        return ScanTree(compilation, RepoCompilation.SnippetTree(compilation));
    }

    private static Scanned ScanSources()
    {
        var compilation = RepoCompilation.Under("src");
        var files = new Dictionary<string, Offences>();
        var unbound = new List<string>();

        foreach (var file in RepoSources.Src.Where(file =>
                     !file.Path.StartsWith(ConnectorsTree, StringComparison.Ordinal)
                     && (file.Text.Contains("IsCancellationRequested", StringComparison.Ordinal) || file.Text.Contains("IsTimeout", StringComparison.Ordinal))))
        {
            var scan = ScanTree(compilation, file.Tree);
            files[file.Path] = scan.Offences;
            unbound.AddRange(scan.Unbound.Select(name => $"{file.Path}: {name}"));
        }

        return new Scanned(files, unbound);
    }

    private static Scan ScanTree(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var handWritten = 0;
        var catchAll = 0;
        var unbound = new List<string>();

        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            switch (node)
            {
                case SimpleNameSyntax name when Spellings.Contains(name.Identifier.ValueText) && model.BoundLoosely(name) is null:
                    unbound.Add($"{name.Identifier.ValueText} at {name.GetLocation().GetLineSpan().StartLinePosition.Line + 1}");
                    break;
                case BinaryExpressionSyntax binary when binary.Kind() is SyntaxKind.LogicalOrExpression or SyntaxKind.LogicalAndExpression:
                    if (IsOffence(model, binary))
                        handWritten++;
                    break;
                case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } negation
                    when Unwrap(negation.Operand) is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalAndExpression } inner
                        && IsNegatedCancellationOfTheCaller(model, inner):
                    handWritten++;
                    break;
                case CatchClauseSyntax { Declaration.Type: { } caught, Filter: { } filter }
                    when model.Bound(caught)?.ToDisplayString() == "System.Exception"
                        && IsTokenLive(model, Unwrap(filter.FilterExpression)):
                    catchAll++;
                    break;
            }
        }

        return new Scan(new Offences(handWritten, catchAll), unbound);
    }

    private static bool IsOffence(SemanticModel model, BinaryExpressionSyntax binary)
    {
        var left = Term(binary.Left, binary.Kind(), rightmost: true);
        var right = Term(binary.Right, binary.Kind(), rightmost: false);

        return binary.Kind() == SyntaxKind.LogicalOrExpression
            ? Pair(left, right, term => IsNotCancelled(model, term), term => IsTokenLive(model, term) || IsTimeoutCall(model, term))
            : Pair(left, right, term => IsCancelledOnly(model, term), term => IsTokenLive(model, term));
    }

    private static bool Pair(ExpressionSyntax left, ExpressionSyntax right, Func<ExpressionSyntax, bool> first, Func<ExpressionSyntax, bool> second) =>
        (first(left) && second(right)) || (second(left) && first(right));

    private static ExpressionSyntax Term(ExpressionSyntax operand, SyntaxKind kind, bool rightmost) =>
        operand is BinaryExpressionSyntax inner && inner.Kind() == kind
            ? Term(rightmost ? inner.Right : inner.Left, kind, rightmost)
            : Unwrap(operand);

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;

        return expression;
    }

    private static bool IsNegatedCancellationOfTheCaller(SemanticModel model, BinaryExpressionSyntax conjunction)
    {
        var (left, right) = (Unwrap(conjunction.Left), Unwrap(conjunction.Right));

        return (IsCancelledAlone(model, left) && IsTokenCancelled(model, right))
            || (IsTokenCancelled(model, left) && IsCancelledAlone(model, right));
    }

    private static bool IsTokenCancelled(SemanticModel model, ExpressionSyntax term) =>
        term is MemberAccessExpressionSyntax { Name: var name }
        && model.BoundLoosely(name) is { } symbol
        && (symbol.IsMember("System.Threading.CancellationToken", "IsCancellationRequested")
            || symbol.IsMember("System.Threading.CancellationTokenSource", "IsCancellationRequested"));

    private static bool IsTokenLive(SemanticModel model, ExpressionSyntax term) =>
        term is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression, Operand: var operand }
        && IsTokenCancelled(model, Unwrap(operand));

    private static bool IsTimeoutCall(SemanticModel model, ExpressionSyntax term) =>
        term is InvocationExpressionSyntax invocation
        && model.BoundLoosely(invocation) is IMethodSymbol method
        && method.IsMember(typeof(CallerCancellation).FullName!, nameof(CallerCancellation.IsTimeout));

    /// <summary>An <c>is</c> test that holds only of <see cref="OperationCanceledException"/> or <see cref="TaskCanceledException"/>.</summary>
    private static bool IsCancelledOnly(SemanticModel model, ExpressionSyntax term) =>
        IsTest(model, term) is { Negated: false, Types: { Count: > 0 } types } && types.All(type => CancelledNames.Contains(type));

    /// <summary>An <c>is</c> test that holds of <see cref="OperationCanceledException"/> alone.</summary>
    private static bool IsCancelledAlone(SemanticModel model, ExpressionSyntax term) =>
        IsTest(model, term) is { Negated: false, Types: [CancelledName] };

    /// <summary><c>x is not OperationCanceledException</c>, or <c>!(x is OperationCanceledException)</c>.</summary>
    private static bool IsNotCancelled(SemanticModel model, ExpressionSyntax term) =>
        term is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression, Operand: var operand }
            ? IsCancelledAlone(model, Unwrap(operand))
            : IsTest(model, term) is { Negated: true, Types: [CancelledName] };

    private sealed record TypeTest(bool Negated, IReadOnlyList<string> Types);

    private static TypeTest? IsTest(SemanticModel model, ExpressionSyntax term) => term switch
    {
        BinaryExpressionSyntax { RawKind: (int)SyntaxKind.IsExpression, Right: var type } =>
            new TypeTest(false, [TypeName(model.Bound(type))]),
        IsPatternExpressionSyntax { Pattern: var pattern } => Flatten(model, pattern, negated: false),
        _ => null,
    };

    private static TypeTest? Flatten(SemanticModel model, PatternSyntax pattern, bool negated) => pattern switch
    {
        UnaryPatternSyntax unary => Flatten(model, unary.Pattern, !negated),
        ParenthesizedPatternSyntax parenthesized => Flatten(model, parenthesized.Pattern, negated),
        BinaryPatternSyntax { RawKind: (int)SyntaxKind.OrPattern } or_ =>
            Flatten(model, or_.Left, negated) is { } left && Flatten(model, or_.Right, negated) is { } right && left.Negated == right.Negated
                ? new TypeTest(negated, [.. left.Types, .. right.Types])
                : null,
        TypePatternSyntax type => new TypeTest(negated, [TypeName(model.Bound(type.Type))]),
        ConstantPatternSyntax constant => new TypeTest(negated, [TypeName(model.Bound(constant.Expression))]),
        DeclarationPatternSyntax declaration => new TypeTest(negated, [TypeName(model.Bound(declaration.Type))]),
        _ => null,
    };

    private static string TypeName(ISymbol? symbol) => symbol is ITypeSymbol type ? type.OriginalDefinition.ToDisplayString() : "";
}
