using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Reports;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A number a fact holds as words cannot be written in its reader's regional format, so no text of a
/// <see cref="ReportText"/> is made from a fractional number: it goes in as a <see cref="ReportNumber"/>.
/// </summary>
/// <remarks>It does not see a number a local variable turned into words before.</remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ReportFactNumberGuardTests
{
    [Fact]
    public void No_fact_writes_a_fractional_number_as_words()
    {
        var compilation = RepoCompilation.Api;
        var scans = RepoSources.Under("src/API/Nocturne.API/Reports").Select(file => Scan(compilation, file.Tree)).ToList();

        scans.Sum(scan => scan.Texts).Should().BeGreaterThan(20, "the scan reads the texts the datasets write");
        scans.SelectMany(scan => scan.Violations).Should().BeEmpty("the view writes a ReportNumber in its reader's format");
    }

    [Theory]
    [InlineData("""ReportText t = $"{ReportFacts.Number(x)} U";""", 1)]
    [InlineData("""ReportText t = $"{x.ToString("0.0")} U";""", 1)]
    [InlineData("""ReportText t = $"{(x > 1 ? $"{ReportFacts.Number(x)} U" : "")}";""", 1)]
    [InlineData("""var t = ReportText.Words(ReportFacts.Number(x));""", 1)]
    [InlineData("""ReportText t = $"{new ReportNumber(x)} U {ReportFacts.Plural(2, "day")}";""", 0)]
    [InlineData("""string t = $"{ReportFacts.Number(x)} U";""", 0)]
    public void The_guard_sees_a_number_turned_into_words(string statement, int violations)
    {
        var tree = CSharpSyntaxTree.ParseText(
            $"namespace Nocturne.API.Reports; internal static class Probe {{ static void M(double x) {{ {statement} }} }}",
            (CSharpParseOptions)RepoCompilation.Api.SyntaxTrees[0].Options);

        Scan(RepoCompilation.Api.AddSyntaxTrees(tree), tree).Violations.Should().HaveCount(violations);
    }

    private static (int Texts, List<string> Violations) Scan(CSharpCompilation compilation, SyntaxTree tree)
    {
        var root = tree.GetRoot();
        if (!root.ToString().Contains("Report", StringComparison.Ordinal))
            return (0, []);
        var model = compilation.GetSemanticModel(tree);
        bool IsText(ExpressionSyntax e) => model.GetTypeInfo(e).ConvertedType?.ToDisplayString() == typeof(ReportText).FullName;
        var texts = root.DescendantNodes().OfType<InterpolatedStringExpressionSyntax>().Where(IsText).Cast<SyntaxNode>()
            .Concat(root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(call => model.GetSymbolInfo(call).Symbol is IMethodSymbol { Name: nameof(ReportText.Words) } method
                    && method.ContainingType.ToDisplayString() == typeof(ReportText).FullName)
                .Select(call => call.ArgumentList))
            .ToList();
        var violations = texts
            .SelectMany(text => text.DescendantNodes().OfType<InvocationExpressionSyntax>())
            .Where(call => model.GetTypeInfo(call).Type?.SpecialType == SpecialType.System_String && TakesAFraction(model, call))
            .Select(call => $"{tree.FilePath}:{call.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {call}")
            .Distinct().ToList();
        return (texts.Count, violations);
    }

    private static bool TakesAFraction(SemanticModel model, InvocationExpressionSyntax call) =>
        call.ArgumentList.Arguments.Select(a => a.Expression)
            .Concat(call.Expression is MemberAccessExpressionSyntax member ? [member.Expression] : [])
            .Any(e => model.GetTypeInfo(e).Type?.SpecialType is SpecialType.System_Double or SpecialType.System_Single or SpecialType.System_Decimal);
}
