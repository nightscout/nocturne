using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The backend has no copy layer, so an action's <c>Label</c> is a <c>NotificationLabel</c> key the web
/// app words, or a value the caller supplied. A string literal or an interpolated string stores English
/// in the row. The scan reads syntax only: it checks the <c>Label</c> assignments of object initializers
/// in a file under <c>src/API</c> that names <c>NotificationActionDto</c>, and sees a literal or an
/// interpolated string anywhere in the assigned expression. A label held in a constant or a variable
/// passes.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NotificationActionLabelGuardTests
{
    [Fact]
    public void NoActionLabelIsEnglishText()
    {
        EnglishLabels(RepoSources.Under("src/API")).Should().BeEmpty(
            "store NotificationLabel.X.ToWireString() and add the key to the web label map");
    }

    [Fact]
    public void ALiteralLabelIsReported()
    {
        EnglishLabels(Sources("new NotificationActionDto { Label = \"Accept\" }")).Should().ContainSingle();
    }

    [Fact]
    public void ATargetTypedLabelLiteralIsReported()
    {
        EnglishLabels(Sources("List<NotificationActionDto> l = [new() { ActionId = \"x\", Label = \"Accept\" }]"))
            .Should().ContainSingle();
    }

    [Fact]
    public void AnInterpolatedLabelIsReported()
    {
        EnglishLabels(Sources("new NotificationActionDto { Label = $\"Open {name}\" }")).Should().ContainSingle();
    }

    [Fact]
    public void ALiteralInAConditionalLabelIsReported()
    {
        EnglishLabels(Sources("new NotificationActionDto { Label = ok ? NotificationLabel.Review.ToWireString() : \"Review\" }"))
            .Should().ContainSingle();
    }

    [Fact]
    public void AKeyOrAVariableLabelPasses()
    {
        EnglishLabels(Sources(
            "new NotificationActionDto { Label = NotificationLabel.Review.ToWireString() }; "
            + "new NotificationActionDto { Label = link.Label }"))
            .Should().BeEmpty();
    }

    [Fact]
    public void ALabelOfAnotherTypeInAFileWithoutActionsPasses()
    {
        var files = new[] { new SourceFile("src/API/A.cs", "class A { object M() => new Other { Label = \"x\" }; }") };
        EnglishLabels(files).Should().BeEmpty();
    }

    private static IReadOnlyList<SourceFile> Sources(string statements) =>
        [new SourceFile("src/API/A.cs", $"class A {{ void M() {{ {statements}; }} }}")];

    private static List<string> EnglishLabels(IEnumerable<SourceFile> sources) =>
        sources
            .Where(file => file.Text.Contains("NotificationActionDto", StringComparison.Ordinal))
            .SelectMany(file => file.Tree.GetRoot().DescendantNodes().OfType<AssignmentExpressionSyntax>()
                .Where(assignment => assignment.Parent is InitializerExpressionSyntax
                    && assignment.Left is IdentifierNameSyntax { Identifier.ValueText: "Label" }
                    && assignment.Right.DescendantNodesAndSelf().Any(IsText))
                .Select(assignment =>
                    $"{file.Path}:{assignment.GetLocation().GetLineSpan().StartLinePosition.Line + 1}"))
            .ToList();

    private static bool IsText(SyntaxNode node) =>
        node.IsKind(SyntaxKind.StringLiteralExpression)
        || node.IsKind(SyntaxKind.InterpolatedStringExpression);
}
