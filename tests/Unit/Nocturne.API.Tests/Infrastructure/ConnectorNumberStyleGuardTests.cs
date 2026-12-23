using System.Globalization;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A connector never reads a comma as a thousands separator: a source that writes "0,8" would be stored as 8.
/// Every parse of a <c>double</c>, <c>float</c>, <c>decimal</c> or <c>Half</c> under <c>src/Connectors</c>
/// names a constant <see cref="NumberStyles"/> without <see cref="NumberStyles.AllowThousands"/>, which the
/// default styles hold, and none goes through <see cref="Convert"/>, which takes no style.
/// </summary>
/// <remarks>It does not see a parse through a type parameter, a <c>TypeConverter</c>, <see cref="IConvertible"/> or another project's helper.</remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ConnectorNumberStyleGuardTests
{
    private const string Connectors = "src/Connectors";

    private static readonly HashSet<string> Names =
        ["Parse", "TryParse", "ToDouble", "ToDecimal", "ToSingle", "ChangeType"];

    private static readonly HashSet<string> NumberTypes = ["double", "float", "decimal", "System.Half"];

    [Fact]
    public void AConnectorParsesNoNumberWithAThousandsSeparator()
    {
        var compilation = RepoCompilation.Under("src");
        var scans = RepoSources.Under(Connectors).Select(file => Scan(compilation, file.Tree)).ToList();

        scans.SelectMany(scan => scan.Unbound).Should().BeEmpty("a parse the scan cannot bind proves nothing about its style");
        scans.Sum(scan => scan.Judged).Should().BePositive("the scan reads the parses the connectors hold");
        scans.SelectMany(scan => scan.Violations).Should().BeEmpty(
            "these can read a decimal comma as a thousands separator; use SourceNumber or NumberStyles.Float");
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
    [InlineData("new[] { s }.Select(double.Parse)")]
    public void TheGuardSeesAParseThatAllowsThousands(string expression) =>
        ScanOf(expression).Violations.Should().ContainSingle();

    [Theory]
    [InlineData("double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)")]
    [InlineData("decimal.Parse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint)")]
    [InlineData("int.Parse(s)")]
    [InlineData("DateTime.Parse(s)")]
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
            if (model.BoundLoosely(name) is not { } symbol)
            {
                findings.Unbound.Add(where);
                continue;
            }

            if (!ReadsNumberText(symbol))
                continue;

            judged++;
            if (!NamesASafeStyle(model, name))
                findings.Violations.Add(where);
        }

        return findings with { Judged = judged };
    }

    /// <summary>A member's own declaration holds its name as a token, so every name node is a use but an argument's label.</summary>
    private static bool IsUsed(SimpleNameSyntax name) => name.Parent is not NameColonSyntax;

    private static bool ReadsNumberText(ISymbol symbol) =>
        symbol is IMethodSymbol { ContainingType: { } type } method
        && (type.ToDisplayString() == "System.Convert"
            ? method.Name is "ToDouble" or "ToDecimal" or "ToSingle" or "ChangeType"
                && method.Parameters[0].Type.SpecialType is SpecialType.System_String or SpecialType.System_Object
            : method.Name is "Parse" or "TryParse" && NumberTypes.Contains(type.ToDisplayString()));

    private static bool NamesASafeStyle(SemanticModel model, SimpleNameSyntax name) =>
        name.Operand().Parent is InvocationExpressionSyntax invocation
        && invocation.ArgumentList.Arguments
            .Where(argument => model.GetTypeInfo(argument.Expression).Type?.ToDisplayString() == "System.Globalization.NumberStyles")
            .Select(argument => model.GetConstantValue(argument.Expression))
            .Any(style => style is { HasValue: true, Value: int flags } && !((NumberStyles)flags).HasFlag(NumberStyles.AllowThousands));
}
