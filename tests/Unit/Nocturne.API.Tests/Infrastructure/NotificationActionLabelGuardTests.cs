using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The backend has no copy layer, so an action's <c>Label</c> is a <c>NotificationLabel</c> key the web
/// app words, or a value the caller supplied. A string literal or an interpolated string stores English
/// in the row. The scan binds every assignment to <c>NotificationActionDto.Label</c> under <c>src</c>, in an
/// initializer (whether or not it names the type) or after it, and sees English anywhere in the value.
/// The same holds for the <c>title</c> and <c>subtitle</c> a notification is created with: an argument of
/// <c>CreateNotificationAsync</c> or <c>CreateNotificationUnlessActiveAsync</c> found by the parameter it is
/// passed to (named or by position), or a value given to <c>InAppNotification.Title</c> or
/// <c>InAppNotification.Subtitle</c>, fails unless <see cref="KeptInEnglish"/> names its method. English is a
/// string literal or an interpolated string, a constant of any type whose value is a string, or a local, a
/// <c>const</c> field or a <c>static readonly</c> field that is the whole argument, or a branch of it, and
/// whose initialiser holds English. A title or subtitle read from a parameter, another member or a call
/// is data and passes. The scan fails on a <c>Label</c> or a creator call it cannot bind.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NotificationActionLabelGuardTests
{
    private const string ActionDto = "Nocturne.Core.Models.NotificationActionDto";

    private const string Stored = "Nocturne.Core.Models.InAppNotification";

    private const string Support = """
        global using Nocturne.Core.Contracts.Notifications;
        global using Nocturne.Core.Models;
        class Titles { public const string Rotate = "Rotate"; public static readonly string Body = $"Hi {Rotate}"; public static readonly string Key = NotificationLabel.Review.ToWireString(); }
        class Other { public string Label = ""; }
        class Request { public string Title = ""; public string Body = ""; }
        static class Ext
        {
            public static void Log(this IInAppNotificationService n, string u, InAppNotificationType t, string text, string? subtitle = null) { }
            public static void Create(this IInAppNotificationService n, List<NotificationActionDto>? actions = null) { }
        }
        """;

    private sealed record Hit(string File, string Member, int Line)
    {
        public override string ToString() => $"{File}:{Line} ({Member})";
    }

    private sealed record Scan(IReadOnlyList<Hit> Labels, IReadOnlyList<Hit> Copy, IReadOnlyList<string> Unbound);

    private static readonly Lazy<Scan> Src = new(
        () => Merge(Trees(RepoCompilation.Under("src")).Select(tree => ScanOf(RepoCompilation.Under("src"), tree))),
        LazyThreadSafetyMode.ExecutionAndPublication);

    [Fact]
    public void NoActionLabelIsEnglishText()
    {
        Src.Value.Unbound.Should().BeEmpty("a Label or a creator call the scan cannot bind proves nothing about the text it holds");
        Src.Value.Labels.Select(hit => hit.ToString()).Should().BeEmpty(
            "store NotificationLabel.X.ToWireString() and add the key to the web label map");
    }

    [Fact]
    public void ALiteralLabelIsReported() =>
        Expect("new NotificationActionDto { ActionId = \"x\", Label = \"Accept\" }", labels: 1);

    [Fact]
    public void ALiteralLabelInAFileThatNeverNamesTheTypeIsReported() =>
        Expect("n.Create(actions: [new() { ActionId = NotificationActionId.Review.ToWireString(), Label = \"Review\" }])", labels: 1);

    [Fact]
    public void ATargetTypedLabelLiteralIsReported() =>
        Expect("List<NotificationActionDto> l = [new() { ActionId = \"x\", Label = \"Accept\" }]", labels: 1);

    [Fact]
    public void ALabelAssignedAfterTheInitializerIsReported() =>
        Expect("var dto = new NotificationActionDto { ActionId = \"x\" }; dto.Label = \"Accept\"", labels: 1);

    [Fact]
    public void ALabelHeldInAConstantIsReported() =>
        Expect("new NotificationActionDto { ActionId = \"x\", Label = Titles.Rotate }", labels: 1);

    [Fact]
    public void AnInterpolatedLabelIsReported() =>
        Expect("new NotificationActionDto { ActionId = \"x\", Label = $\"Open {name}\" }", labels: 1);

    [Fact]
    public void ALiteralInAConditionalLabelIsReported() =>
        Expect("new NotificationActionDto { ActionId = \"x\", Label = ok ? NotificationLabel.Review.ToWireString() : \"Review\" }", labels: 1);

    [Fact]
    public void AKeyOrAVariableLabelPasses() =>
        Expect(
            "new NotificationActionDto { ActionId = \"x\", Label = NotificationLabel.Review.ToWireString() }; "
            + "new NotificationActionDto { ActionId = \"x\", Label = link.Label }",
            labels: 0);

    [Fact]
    public void ALabelOfAnotherTypeWithNoActionIdPasses() =>
        Expect("new Other { Label = \"x\" }", labels: 0);

    [Fact]
    public void ALabelItCannotBindFails() =>
        Of("new Missing { Label = \"x\" }").Unbound.Should().NotBeEmpty();

    private const string MirroredToDesktop = "mirrored to desktop, which cannot show keys (#5746)";

    private static readonly IReadOnlyDictionary<(string File, string Member), string> KeptInEnglish =
        new Dictionary<(string, string), string>
        {
            [("src/API/Nocturne.API/Middleware/Handlers/ApiKeyHandler.cs", "SendRotationNudgeAsync")] = MirroredToDesktop,
        };

    [Fact]
    public void NoNotificationTitleOrSubtitleIsEnglishText()
    {
        Src.Value.Copy.Where(hit => !KeptInEnglish.ContainsKey((hit.File, hit.Member))).Select(hit => hit.ToString())
            .Should().BeEmpty("store NotificationLabel.X.ToWireString() and add the key to the web label map");
    }

    [Fact]
    public void EveryAllowedSiteStillHoldsEnglishCopy()
    {
        var found = Src.Value.Copy.Select(hit => (hit.File, hit.Member)).ToHashSet();
        KeptInEnglish.Keys.Where(site => !found.Contains(site)).Should().BeEmpty("delete the entry once the site is keyed");
    }

    [Fact]
    public void ALiteralTitleIsReported() =>
        Expect("n.CreateNotificationAsync(u, t, \"Rotate\")", copy: 1);

    [Fact]
    public void ATitleHeldInAConstantOfAnotherTypeIsReported() =>
        Expect("n.CreateNotificationAsync(u, t, Titles.Rotate)", copy: 1);

    [Fact]
    public void ANamedLiteralTitleAndSubtitleAreReported() =>
        Expect("n.CreateNotificationUnlessActiveAsync(u, t, title: \"A\", sourceId: s, subtitle: \"B\")", copy: 2);

    [Fact]
    public void AnInterpolatedTitleIsReportedWithItsMethod() =>
        Of("n.CreateNotificationAsync(u, t, $\"From {name}\")").Copy
            .Should().ContainSingle().Which.Member.Should().Be("M");

    [Fact]
    public void ALocalHoldingEnglishIsReported() =>
        Expect("var title = $\"Eat {name}\"; n.CreateNotificationAsync(u, t, title, subtitle: title)", copy: 2);

    [Fact]
    public void APositionalLiteralSubtitleIsReportedForEachMethod()
    {
        Expect("n.CreateNotificationAsync(u, t, key, null, null, null, null, \"English\")", copy: 1);
        Expect("n.CreateNotificationUnlessActiveAsync(u, t, key, s, null, null, \"English\")", copy: 1);
    }

    [Fact]
    public void APositionalKeyInTheSubtitlePositionPasses()
    {
        Expect("n.CreateNotificationAsync(u, t, key, null, null, null, null, NotificationLabel.Review.ToWireString())", copy: 0);
        Expect("n.CreateNotificationUnlessActiveAsync(u, t, key, s, null, null, request.Body)", copy: 0);
    }

    [Fact]
    public void AFieldHoldingEnglishIsReported() =>
        Expect(
            "n.CreateNotificationAsync(u, t, Title, subtitle: Body)",
            copy: 2,
            members: "private const string Title = \"Rotate\"; private static readonly string Body = $\"Hi {Title}\";");

    [Fact]
    public void AFieldOfAnotherTypeHoldingEnglishIsReported() =>
        Expect("n.CreateNotificationAsync(u, t, key, subtitle: Titles.Body)", copy: 1);

    [Fact]
    public void AFieldHoldingAKeyPasses() =>
        Expect(
            "n.CreateNotificationAsync(u, t, Key, subtitle: Titles.Key)",
            copy: 0,
            members: "private static readonly string Key = NotificationLabel.Review.ToWireString();");

    [Fact]
    public void AKeyAParameterAMemberOrACallPasses() =>
        Expect(
            "var k = NotificationLabel.Review.ToWireString(); "
            + "n.CreateNotificationAsync(u, t, NotificationLabel.Review.ToWireString(), subtitle: k); "
            + "n.CreateNotificationAsync(u, t, request.Title, subtitle: request.Body); "
            + "n.CreateNotificationUnlessActiveAsync(u, t, Name(), s, subtitle: message)",
            copy: 0);

    [Fact]
    public void EnglishInAStoredNotificationIsReported() =>
        Expect("new InAppNotification { Title = \"Low\", Subtitle = $\"After {name}\" }", copy: 2);

    [Fact]
    public void AKeyInAStoredNotificationPasses() =>
        Expect("new InAppNotification { Title = Name(), Subtitle = NotificationLabel.Review.ToWireString() }", copy: 0);

    [Fact]
    public void ATitleOfAnotherTypePasses() =>
        Expect("new Request { Title = \"x\" }", copy: 0);

    [Fact]
    public void ALiteralInAnotherArgumentPasses() =>
        Expect("n.CreateNotificationAsync(u, t, key, icon: \"key\", source: \"api-key-handler\")", copy: 0);

    [Fact]
    public void ALiteralInACallOfAnotherNamePasses() =>
        Expect("n.Log(u, t, \"text\", subtitle: \"text\")", copy: 0);

    [Fact]
    public void ACreatorCallItCannotBindFails() =>
        Of("n.CreateNotificationAsync(u, t, \"x\", 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11)").Unbound.Should().NotBeEmpty();

    private static readonly HashSet<string> Creators =
        ["CreateNotificationAsync", "CreateNotificationUnlessActiveAsync"];

    private static readonly HashSet<string> CopyParameters = ["title", "subtitle"];

    private static void Expect(string statements, int labels = 0, int copy = 0, string members = "")
    {
        var scan = Of(statements, members);

        scan.Unbound.Should().BeEmpty();
        scan.Labels.Should().HaveCount(labels);
        scan.Copy.Should().HaveCount(copy);
    }

    private static Scan Of(string statements, string members = "")
    {
        var compilation = RepoCompilation.OfSnippet(
            $"class A {{ {members} string Name() => \"\"; void M(IInAppNotificationService n, string u, InAppNotificationType t, string s, string key, string name, string message, bool ok, Request request, NotificationActionDto link) {{ {statements}; }} }}",
            Support);
        return ScanOf(compilation, RepoCompilation.SnippetTree(compilation));
    }

    private static IEnumerable<SyntaxTree> Trees(CSharpCompilation compilation) =>
        compilation.SyntaxTrees.Where(tree => tree.FilePath.StartsWith("src/", StringComparison.Ordinal));

    private static Scan Merge(IEnumerable<Scan> scans)
    {
        var all = scans.ToList();
        return new Scan([.. all.SelectMany(scan => scan.Labels)], [.. all.SelectMany(scan => scan.Copy)], [.. all.SelectMany(scan => scan.Unbound)]);
    }

    private static Scan ScanOf(CSharpCompilation compilation, SyntaxTree tree)
    {
        var labels = new List<Hit>();
        var copy = new List<Hit>();
        var unbound = new List<string>();
        var text = tree.GetText().ToString();

        if (!text.Contains("Label", StringComparison.Ordinal) && !text.Contains("CreateNotification", StringComparison.Ordinal)
            && !text.Contains("InAppNotification", StringComparison.Ordinal))
            return new Scan(labels, copy, unbound);

        var model = compilation.GetSemanticModel(tree);

        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is AssignmentExpressionSyntax assignment && NameOf(assignment.Left) is { Identifier.ValueText: "Label" } name)
            {
                if (model.Bound(name) is not { } property)
                    unbound.Add(Describe(tree, node));
                else if (property.IsMember(ActionDto, "Label") && HoldsText(compilation, model, assignment.Right, 0))
                    labels.Add(Located(tree, node, ""));
            }
            else if (node is AssignmentExpressionSyntax stored && NameOf(stored.Left) is { Identifier.ValueText: "Title" or "Subtitle" } copyName
                && model.Bound(copyName) is { } copied
                && (copied.IsMember(Stored, "Title") || copied.IsMember(Stored, "Subtitle")))
            {
                if (HoldsText(compilation, model, stored.Right, 0))
                    copy.Add(Located(tree, node, MemberOf(node)));
            }
            else if (node is InvocationExpressionSyntax call && NameOf(call.Expression) is { } called && Creators.Contains(called.Identifier.ValueText))
            {
                if (model.Bound(call) is not IMethodSymbol method)
                {
                    unbound.Add(Describe(tree, node));
                    continue;
                }

                foreach (var argument in call.ArgumentList.Arguments.Where(argument => CopyParameters.Contains(ParameterOf(argument, call, method)?.Name ?? "")))
                {
                    if (HoldsText(compilation, model, argument.Expression, 0))
                        copy.Add(Located(tree, argument, MemberOf(call)));
                }
            }
        }

        return new Scan(labels, copy, unbound);
    }

    private static SimpleNameSyntax? NameOf(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax name => name,
        MemberAccessExpressionSyntax access => access.Name,
        MemberBindingExpressionSyntax binding => binding.Name,
        _ => null,
    };

    private static IParameterSymbol? ParameterOf(ArgumentSyntax argument, InvocationExpressionSyntax call, IMethodSymbol method)
    {
        if (argument.NameColon is { } colon)
            return method.Parameters.FirstOrDefault(parameter => parameter.Name == colon.Name.Identifier.ValueText);

        var index = call.ArgumentList.Arguments.IndexOf(argument);
        return index < method.Parameters.Length ? method.Parameters[index] : null;
    }

    private static bool HoldsText(CSharpCompilation compilation, SemanticModel model, ExpressionSyntax expression, int depth) =>
        expression.DescendantNodesAndSelf().Any(node => IsText(model, node))
        || (depth < 4 && HeldVariables(model, expression).Any(variable => variable.Initializer is { } initializer
            && HoldsText(compilation, compilation.GetSemanticModel(initializer.SyntaxTree), initializer.Value, depth + 1)));

    private static bool IsText(SemanticModel model, SyntaxNode node) =>
        node is InterpolatedStringExpressionSyntax
        || (node is ExpressionSyntax expression && model.GetConstantValue(expression) is { HasValue: true, Value: string });

    private static IEnumerable<VariableDeclaratorSyntax> HeldVariables(SemanticModel model, ExpressionSyntax expression)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return HeldVariables(model, parenthesized.Expression);
            case ConditionalExpressionSyntax conditional:
                return HeldVariables(model, conditional.WhenTrue).Concat(HeldVariables(model, conditional.WhenFalse));
            case BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.CoalesceExpression):
                return HeldVariables(model, binary.Left).Concat(HeldVariables(model, binary.Right));
            case IdentifierNameSyntax or MemberAccessExpressionSyntax:
                return model.Bound(expression) switch
                {
                    ILocalSymbol local => Declarators(local),
                    IFieldSymbol { IsConst: true } field => Declarators(field),
                    IFieldSymbol { IsStatic: true, IsReadOnly: true } field => Declarators(field),
                    _ => [],
                };
            default:
                return [];
        }
    }

    private static IEnumerable<VariableDeclaratorSyntax> Declarators(ISymbol symbol) =>
        symbol.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()).OfType<VariableDeclaratorSyntax>();

    private static Hit Located(SyntaxTree tree, SyntaxNode node, string member) =>
        new(tree.FilePath, member, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1);

    private static string Describe(SyntaxTree tree, SyntaxNode node) =>
        $"{tree.FilePath}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {string.Join(' ', node.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))}";

    private static string MemberOf(SyntaxNode node) =>
        node.Ancestors().OfType<MemberDeclarationSyntax>().Select(MemberName).FirstOrDefault() ?? "";

    private static string MemberName(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => method.Identifier.ValueText,
        ConstructorDeclarationSyntax constructor => constructor.Identifier.ValueText,
        _ => "",
    };
}
