using System.Collections.Immutable;
using System.Globalization;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A number read from text means the same on every server and never holds a thousands separator: "0,8" read
/// with one is 8. Every parse of a <c>double</c>, <c>float</c>, <c>decimal</c> or <c>Half</c> under <c>src</c>
/// names the invariant culture and a constant <see cref="NumberStyles"/> without
/// <see cref="NumberStyles.AllowThousands"/>, which the default styles hold. None goes through
/// <see cref="Convert"/> or <see cref="IConvertible"/>, which take no style.
/// </summary>
/// <remarks>
/// It does not see a parse through a type parameter, a <c>TypeConverter</c> or a configuration binder, nor a
/// boxed number turned into text in the server's culture before it is parsed (<c>value.ToString()</c>).
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NumberTextGuardTests
{
    private const string Sources = "src";

    private static readonly HashSet<string> Names =
        ["Parse", "TryParse", "ToDouble", "ToDecimal", "ToSingle", "ChangeType", "ToType"];

    private static readonly HashSet<string> NumberTypes = ["double", "float", "decimal", "System.Half"];

    private static readonly HashSet<string> InvariantCultures =
        ["System.Globalization.CultureInfo.InvariantCulture", "System.Globalization.NumberFormatInfo.InvariantInfo"];

    [Fact]
    public void EveryNumberIsParsedInTheInvariantCultureWithoutThousandsSeparators()
    {
        var compilation = RepoCompilation.Under(Sources);
        var scans = RepoSources.Under(Sources).Select(file => Scan(compilation, file.Tree)).ToList();

        scans.SelectMany(scan => scan.Unbound).Should().BeEmpty("a parse the scan cannot bind proves nothing about how it reads");
        scans.Sum(scan => scan.Judged).Should().BePositive("the scan reads the parses the sources hold");
        scans.SelectMany(scan => scan.Violations).Should().BeEmpty(
            "these read a number by the server's culture or with thousands separators; use SourceNumber, or NumberStyles.Float with CultureInfo.InvariantCulture");
    }

    [Theory]
    [InlineData("double.Parse(s)")]
    [InlineData("double.TryParse(s, out _)")]
    [InlineData("float.TryParse(s, out _)")]
    [InlineData("decimal.TryParse(s, out _)")]
    [InlineData("System.Half.TryParse(s, out _)")]
    [InlineData("System.Double.Parse(s)")]
    [InlineData("double.TryParse(s, CultureInfo.InvariantCulture, out _)")]
    [InlineData("double.TryParse(s.AsSpan(), out _)")]
    [InlineData("double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out _)")]
    [InlineData("decimal.Parse(s, NumberStyles.Number)")]
    [InlineData("double.Parse(s, NumberStyles.Float | NumberStyles.AllowThousands)")]
    [InlineData("double.Parse(provider: null, style: NumberStyles.Currency, s: s)")]
    [InlineData("double.Parse(s, style)")]
    [InlineData("Convert.ToDouble(s)")]
    [InlineData("Convert.ToDecimal(s, CultureInfo.InvariantCulture)")]
    [InlineData("Convert.ToSingle((object)s)")]
    [InlineData("Convert.ChangeType(s, typeof(double))")]
    [InlineData("((System.IConvertible)s).ToDecimal(CultureInfo.InvariantCulture)")]
    [InlineData("((System.IConvertible)s).ToType(typeof(double), CultureInfo.InvariantCulture)")]
    [InlineData("new[] { s }.Select(double.Parse)")]
    [InlineData("double.TryParse(Missing.Text, out var number)")]
    [InlineData("double.Parse(s, NumberStyles.Float)")]
    [InlineData("double.Parse(s, NumberStyles.Float, null)")]
    [InlineData("double.TryParse(s, NumberStyles.Float, CultureInfo.CurrentCulture, out _)")]
    [InlineData("decimal.TryParse(s, NumberStyles.Float, new CultureInfo(\"de-DE\"), out _)")]
    [InlineData("double.TryParse(s, NumberStyles.Float, NumberFormatInfo.CurrentInfo, out _)")]
    public void TheGuardSeesAParseThatFollowsTheCultureOrAllowsThousands(string expression) =>
        ScanOf(expression).Violations.Should().ContainSingle();

    [Theory]
    [InlineData("double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)")]
    [InlineData("decimal.Parse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture)")]
    [InlineData("double.Parse(provider: NumberFormatInfo.InvariantInfo, style: NumberStyles.Float, s: s)")]
    [InlineData("int.Parse(s)")]
    [InlineData("DateTime.Parse(s)")]
    [InlineData("bool.TryParse(Missing.Text, out var flag)")]
    [InlineData("Convert.ToDouble(1)")]
    public void TheGuardAdmitsAParseThatDoesNot(string expression)
    {
        var scan = ScanOf(expression);

        scan.Violations.Should().BeEmpty();
        scan.Unbound.Should().BeEmpty();
    }

    [Fact]
    public void TheGuardReportsAParseItCannotBind() =>
        ScanOf("Missing.Parse(s)").Unbound.Should().ContainSingle();

    private sealed record Findings(List<string> Violations, List<string> Unbound, int Judged);

    private static Findings ScanOf(string expression)
    {
        var compilation = RepoCompilation.OfSnippet(
            $$"""
            using System.Globalization;
            class C { object M(string s, NumberStyles style) => {{expression}}; }
            """);
        return Scan(compilation, RepoCompilation.SnippetTree(compilation));
    }

    private static Findings Scan(CSharpCompilation compilation, SyntaxTree tree)
    {
        var findings = new Findings([], [], 0);
        var names = tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>()
            .Where(name => Names.Contains(name.Identifier.ValueText) && IsUsed(name))
            .ToList();
        if (names.Count == 0)
            return findings;

        var model = compilation.GetSemanticModel(tree);
        var judged = 0;
        foreach (var name in names)
        {
            var where = $"{tree.FilePath}:{tree.GetLineSpan(name.Span).StartLinePosition.Line + 1}: {name.Operand()}";
            var symbols = Symbols(model.GetSymbolInfo(name));
            if (symbols.IsEmpty)
            {
                findings.Unbound.Add(where);
                continue;
            }

            if (!symbols.Any(ReadsNumberText))
                continue;

            judged++;
            if (!NamesASafeStyle(model, name) || !NamesTheInvariantCulture(model, name))
                findings.Violations.Add(where);
        }

        return findings with { Judged = judged };
    }

    /// <summary>
    /// What a name binds to, or its candidates when an argument has a type from outside the references:
    /// the overloads of one method, of which each reads a number or none does.
    /// </summary>
    private static ImmutableArray<ISymbol> Symbols(SymbolInfo info) =>
        info.Symbol is { } symbol ? [symbol] : info.CandidateSymbols;

    /// <summary>A member's own declaration holds its name as a token, so every name node is a use but an argument's label.</summary>
    private static bool IsUsed(SimpleNameSyntax name) => name.Parent is not NameColonSyntax;

    private static bool ReadsNumberText(ISymbol symbol) =>
        symbol is IMethodSymbol { ContainingType: { } type } method
        && type.ToDisplayString() switch
        {
            "System.Convert" => method.Name is "ToDouble" or "ToDecimal" or "ToSingle" or "ChangeType"
                && method.Parameters[0].Type.SpecialType is SpecialType.System_String or SpecialType.System_Object,
            "System.IConvertible" => method.Name is "ToDouble" or "ToDecimal" or "ToSingle" or "ToType",
            var number => method.Name is "Parse" or "TryParse" && NumberTypes.Contains(number),
        };

    private static bool NamesASafeStyle(SemanticModel model, SimpleNameSyntax name) =>
        Arguments(name)
            .Where(argument => model.GetTypeInfo(argument).Type?.ToDisplayString() == "System.Globalization.NumberStyles")
            .Select(argument => model.GetConstantValue(argument))
            .Any(style => style is { HasValue: true, Value: int flags } && !((NumberStyles)flags).HasFlag(NumberStyles.AllowThousands));

    private static bool NamesTheInvariantCulture(SemanticModel model, SimpleNameSyntax name) =>
        Arguments(name).Any(argument => model.Bound(argument) is { } symbol && InvariantCultures.Contains(symbol.ToDisplayString()));

    private static IEnumerable<ExpressionSyntax> Arguments(SimpleNameSyntax name) =>
        name.Operand().Parent is InvocationExpressionSyntax invocation
            ? invocation.ArgumentList.Arguments.Select(argument => argument.Expression)
            : [];
}
