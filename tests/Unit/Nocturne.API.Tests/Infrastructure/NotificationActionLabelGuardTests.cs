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
/// The same holds for the <c>title</c> and <c>subtitle</c> a notification is created with: a call to
/// <c>CreateNotificationAsync</c> or <c>CreateNotificationUnlessActiveAsync</c> whose argument is, or is
/// a local initialised from, a literal or an interpolated string fails unless <see cref="Interpolated"/>
/// names its method. A local, or a <c>const</c> or <c>static readonly</c> field of the same type, counts
/// as text when its initialiser is. A title or subtitle read from a parameter, another member or a call
/// is data and passes.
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

    private const string NeedsParameters = "interpolated: needs notification parameters";
    private const string MirroredToDesktop = "mirrored to desktop, which cannot show keys (#5746)";

    private static readonly IReadOnlyDictionary<(string File, string Member), string> Interpolated =
        new Dictionary<(string, string), string>
        {
            [("src/API/Nocturne.API/Services/Identity/MembershipRequestService.cs", "TellDecidersAsync")] = NeedsParameters,
            [("src/API/Nocturne.API/Services/Treatments/MealMatchingService.cs", "CreateMatchNotificationAsync")] = NeedsParameters,
            [("src/API/Nocturne.API/Middleware/Handlers/ApiKeyHandler.cs", "SendRotationNudgeAsync")] = MirroredToDesktop,
        };

    [Fact]
    public void NoNotificationTitleOrSubtitleIsEnglishText()
    {
        var found = EnglishCopy(RepoSources.Src);
        found.Where(hit => !Interpolated.ContainsKey((hit.File, hit.Member))).Select(hit => hit.ToString())
            .Should().BeEmpty("store NotificationLabel.X.ToWireString() and add the key to the web label map");
    }

    [Fact]
    public void EveryAllowedInterpolatedSiteStillHoldsEnglishCopy()
    {
        var found = EnglishCopy(RepoSources.Src).Select(hit => (hit.File, hit.Member)).ToHashSet();
        Interpolated.Keys.Where(site => !found.Contains(site)).Should().BeEmpty("delete the entry once the site is keyed");
    }

    [Fact]
    public void ALiteralTitleIsReported()
    {
        EnglishCopy(Sources("n.CreateNotificationAsync(u, t, \"Rotate\")")).Should().ContainSingle();
    }

    [Fact]
    public void ANamedLiteralTitleAndSubtitleAreReported()
    {
        EnglishCopy(Sources("n.CreateNotificationUnlessActiveAsync(u, t, title: \"A\", sourceId: s, subtitle: \"B\")"))
            .Should().HaveCount(2);
    }

    [Fact]
    public void AnInterpolatedTitleIsReportedWithItsMethod()
    {
        EnglishCopy(Sources("n.CreateNotificationAsync(u, t, $\"From {name}\")"))
            .Should().ContainSingle().Which.Member.Should().Be("M");
    }

    [Fact]
    public void ALocalHoldingEnglishIsReported()
    {
        EnglishCopy(Sources("var title = $\"Eat {x}\"; n.CreateNotificationAsync(u, t, title, subtitle: title)"))
            .Should().HaveCount(2);
    }

    [Fact]
    public void APositionalLiteralSubtitleIsReportedForEachMethod()
    {
        EnglishCopy(Sources("n.CreateNotificationAsync(u, t, key, null, null, null, null, \"English\")"))
            .Should().ContainSingle();
        EnglishCopy(Sources("n.CreateNotificationUnlessActiveAsync(u, t, key, s, null, null, \"English\")"))
            .Should().ContainSingle();
    }

    [Fact]
    public void APositionalKeyInTheSubtitlePositionPasses()
    {
        EnglishCopy(Sources("n.CreateNotificationAsync(u, t, key, null, null, null, null, NotificationLabel.A.ToWireString())"))
            .Should().BeEmpty();
        EnglishCopy(Sources("n.CreateNotificationUnlessActiveAsync(u, t, key, s, null, null, request.Body)"))
            .Should().BeEmpty();
    }

    [Fact]
    public void AFieldHoldingEnglishIsReported()
    {
        var files = new[]
        {
            new SourceFile("src/API/A.cs",
                "class A { private const string Title = \"Rotate\"; private static readonly string Body = $\"Hi {X}\"; "
                + "void M() { n.CreateNotificationAsync(u, t, Title, subtitle: Body); } }"),
        };
        EnglishCopy(files).Should().HaveCount(2);
    }

    [Fact]
    public void AFieldHoldingAKeyOrAFieldOfAnotherTypePasses()
    {
        var files = new[]
        {
            new SourceFile("src/API/A.cs",
                "class A { private static readonly string Key = NotificationLabel.A.ToWireString(); "
                + "void M() { n.CreateNotificationAsync(u, t, Key, subtitle: Body); } } "
                + "class B { private const string Body = \"English\"; }"),
        };
        EnglishCopy(files).Should().BeEmpty();
    }

    [Fact]
    public void AKeyAParameterAMemberOrACallPasses()
    {
        EnglishCopy(Sources(
            "var key = NotificationLabel.Review.ToWireString(); "
            + "n.CreateNotificationAsync(u, t, NotificationLabel.Review.ToWireString(), subtitle: key); "
            + "n.CreateNotificationAsync(u, t, request.Title, subtitle: request.Body); "
            + "n.CreateNotificationUnlessActiveAsync(u, t, Name(), s, subtitle: message)"))
            .Should().BeEmpty();
    }

    [Fact]
    public void ALiteralInAnotherArgumentPasses()
    {
        EnglishCopy(Sources("n.CreateNotificationAsync(u, t, key, icon: \"key\", source: \"api-key-handler\")"))
            .Should().BeEmpty();
    }

    [Fact]
    public void ALiteralInACallOfAnotherNamePasses()
    {
        EnglishCopy(Sources("n.Log(u, t, \"text\", subtitle: \"text\")")).Should().BeEmpty();
    }

    private static readonly HashSet<string> Creators =
        ["CreateNotificationAsync", "CreateNotificationUnlessActiveAsync"];

    private const int TitlePosition = 2;

    private static readonly Dictionary<string, int> SubtitlePosition = new()
    {
        ["CreateNotificationAsync"] = 7,
        ["CreateNotificationUnlessActiveAsync"] = 6,
    };

    private sealed record CopyHit(string File, string Member, int Line)
    {
        public override string ToString() => $"{File}:{Line} ({Member})";
    }

    private static List<CopyHit> EnglishCopy(IEnumerable<SourceFile> sources) =>
        sources
            .SelectMany(file => file.Tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(call => Creators.Contains(CalledName(call)))
                .SelectMany(call => CopyArguments(call).Where(argument => HoldsText(argument.Expression, call))
                    .Select(argument => new CopyHit(
                        file.Path,
                        call.Ancestors().OfType<MemberDeclarationSyntax>().Select(MemberName).FirstOrDefault() ?? "",
                        argument.GetLocation().GetLineSpan().StartLinePosition.Line + 1))))
            .ToList();

    private static string? CalledName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        IdentifierNameSyntax name => name.Identifier.ValueText,
        _ => null,
    } ?? "";

    private static IEnumerable<ArgumentSyntax> CopyArguments(InvocationExpressionSyntax call) =>
        call.ArgumentList.Arguments.Where((argument, index) => argument.NameColon?.Name.Identifier.ValueText switch
        {
            "title" or "subtitle" => true,
            null => index == TitlePosition || index == SubtitlePosition[CalledName(call)],
            _ => false,
        });

    private static bool HoldsText(ExpressionSyntax expression, SyntaxNode call) =>
        expression.DescendantNodesAndSelf().Any(IsText)
        || (expression is IdentifierNameSyntax name
            && (LocalsOf(call).Concat(FieldsOf(call))
                .Any(variable => variable.Identifier.ValueText == name.Identifier.ValueText
                    && variable.Initializer is { } initializer
                    && initializer.Value.DescendantNodesAndSelf().Any(IsText))));

    private static IEnumerable<VariableDeclaratorSyntax> LocalsOf(SyntaxNode call) =>
        call.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault() is { } member
            ? member.DescendantNodes().OfType<VariableDeclaratorSyntax>()
            : [];

    private static IEnumerable<VariableDeclaratorSyntax> FieldsOf(SyntaxNode call) =>
        call.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is { } type
            ? type.Members.OfType<FieldDeclarationSyntax>()
                .Where(field => field.Modifiers.Any(SyntaxKind.ConstKeyword)
                    || (field.Modifiers.Any(SyntaxKind.StaticKeyword) && field.Modifiers.Any(SyntaxKind.ReadOnlyKeyword)))
                .SelectMany(field => field.Declaration.Variables)
            : [];

    private static string MemberName(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => method.Identifier.ValueText,
        ConstructorDeclarationSyntax constructor => constructor.Identifier.ValueText,
        _ => "",
    };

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
