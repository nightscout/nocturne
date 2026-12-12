using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The backend has no copy layer, so an action's <c>Label</c> is a <c>NotificationLabel</c> key the web
/// app words, or a value the caller supplied. A string literal or an interpolated string stores English
/// in the row. The scan reads syntax only: it checks every object initializer under <c>src</c> that
/// assigns <c>ActionId</c>, which only <c>NotificationActionDto</c> has, and sees a literal or an
/// interpolated string anywhere in the <c>Label</c> assigned beside it, whether or not the initializer
/// names the type. A label held in a constant or a variable passes. Known blind spot: a later member
/// assignment (<c>dto.Label = "x";</c>), which without types cannot be told from another type's label.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NotificationActionLabelGuardTests
{
    [Fact]
    public void NoActionLabelIsEnglishText()
    {
        EnglishLabels(RepoSources.Src).Should().BeEmpty(
            "store NotificationLabel.X.ToWireString() and add the key to the web label map");
    }

    [Fact]
    public void ALiteralLabelIsReported()
    {
        EnglishLabels(Sources("new NotificationActionDto { ActionId = \"x\", Label = \"Accept\" }")).Should().ContainSingle();
    }

    [Fact]
    public void ALiteralLabelInAFileThatNeverNamesTheTypeIsReported()
    {
        EnglishLabels(Sources("n.Create(actions: [new() { ActionId = NotificationActionId.Review.ToWireString(), Label = \"Review\" }])"))
            .Should().ContainSingle();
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
        EnglishLabels(Sources("new NotificationActionDto { ActionId = \"x\", Label = $\"Open {name}\" }")).Should().ContainSingle();
    }

    [Fact]
    public void ALiteralInAConditionalLabelIsReported()
    {
        EnglishLabels(Sources("new NotificationActionDto { ActionId = \"x\", Label = ok ? NotificationLabel.Review.ToWireString() : \"Review\" }"))
            .Should().ContainSingle();
    }

    [Fact]
    public void AKeyOrAVariableLabelPasses()
    {
        EnglishLabels(Sources(
            "new NotificationActionDto { ActionId = \"x\", Label = NotificationLabel.Review.ToWireString() }; "
            + "new NotificationActionDto { ActionId = \"x\", Label = link.Label }"))
            .Should().BeEmpty();
    }

    [Fact]
    public void ALabelOfAnotherTypeWithNoActionIdPasses()
    {
        var files = new[] { new SourceFile("src/API/A.cs", "class A { object M() => new Other { Label = \"x\" }; }") };
        EnglishLabels(files).Should().BeEmpty();
    }

    private static IReadOnlyList<SourceFile> Sources(string statements) =>
        [new SourceFile("src/API/A.cs", $"class A {{ void M() {{ {statements}; }} }}")];

    private static List<string> EnglishLabels(IEnumerable<SourceFile> sources) =>
        sources
            .SelectMany(file => file.Tree.GetRoot().DescendantNodes().OfType<InitializerExpressionSyntax>()
                .Where(initializer => initializer.Expressions.OfType<AssignmentExpressionSyntax>().Any(IsActionId))
                .SelectMany(initializer => initializer.Expressions.OfType<AssignmentExpressionSyntax>())
                .Where(assignment => assignment.Left is IdentifierNameSyntax { Identifier.ValueText: "Label" }
                    && assignment.Right.DescendantNodesAndSelf().Any(IsText))
                .Select(assignment =>
                    $"{file.Path}:{assignment.GetLocation().GetLineSpan().StartLinePosition.Line + 1}"))
            .ToList();

    private static bool IsActionId(AssignmentExpressionSyntax assignment) =>
        assignment.Left is IdentifierNameSyntax { Identifier.ValueText: "ActionId" };

    private static bool IsText(SyntaxNode node) =>
        node.IsKind(SyntaxKind.StringLiteralExpression)
        || node.IsKind(SyntaxKind.InterpolatedStringExpression);
}
