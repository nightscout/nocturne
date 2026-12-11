using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Services.NotificationTemplates;
using Nocturne.API.Services.Notifications;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Deleting an account removes the notices <see cref="NotificationSubjectNaming"/> declares as naming
/// the person. A notice type outside the registry, or a template that does not say whether it names a
/// person, would leave a name in someone else's inbox with nothing to catch it. Every type created
/// under <c>src</c> has a template, and every template's <see cref="NotificationTemplate.NamesSubject"/>
/// agrees with the catalogue. Every registered type has a producer: its wire string as a string literal, or
/// its enum member, in code under <c>src</c> other than the enum, the registry and the catalogue; a comment
/// never counts.
/// </summary>
/// <remarks>
/// The scan reads syntax only. It follows the type argument through a literal, a constant, a method
/// returning constants and the parameter of a private method to its callers in the same file. A type it cannot read is
/// reported, unless the member is listed as taking its type from the caller or as passing it through
/// a path the scan cannot follow, in which case the listed constants are checked instead and a new
/// type passed that way is not seen.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NotificationTypeGuardTests
{
    private static readonly HashSet<string> CreateMethods =
        ["CreateNotificationAsync", "CreateNotificationUnlessActiveAsync"];

    private static readonly HashSet<string> CallerSupplied =
    [
        "src/API/Nocturne.API/Controllers/V4/Monitoring/NotificationsController.cs: NotificationsController.CreateNotification",
    ];

    private static readonly Dictionary<string, string[]> PassedThroughATuple = new()
    {
        ["src/API/Nocturne.API/Services/Platform/Releases/ReleaseNoticeJob.cs: ReleaseNoticeJob.NotifyOwnerAsync"] =
            ["InAppNotificationType.SystemUpdateAvailable", "InAppNotificationType.SystemReleaseInstalled"],
        ["src/API/Nocturne.API/Services/Notifications/OwnerNotices.cs: OwnerNotices.ReconcileAsync"] =
        [
            "InAppNotificationType.SystemInstanceKeyChanged",
            "InAppNotificationType.SystemInstanceKeyChangedPlatform",
            "InAppNotificationType.SystemKeyRingUnencrypted",
        ],
        ["src/API/Nocturne.API/Services/Notifications/External/ExternalNotificationService.cs: ExternalNotificationService.CreateAsync"] =
            ["InAppNotificationType.ExternalOperator", "InAppNotificationType.ExternalApp"],
    };

    private static readonly IReadOnlyList<NotificationTemplate> Templates =
        [.. new NotificationTemplateRegistry().AddBuiltInTemplates().Templates];

    private const string MigrationsDirectory =
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/";

    /// <summary>
    /// Every notice wire type a release has registered, retired ones included. The account-deletion
    /// scrub only reaches catalogued types, so rows stored under a type that is no longer registered
    /// stay in <c>in_app_notifications</c> unless a migration removes them, or the type never stored a
    /// row (<see cref="RetiredWithoutRows"/>).
    /// </summary>
    private static readonly string[] KnownTypes =
    [
        "alert.firing",
        "alert.unevaluable",
        "alert.held",
        "alerts.channelNotSending",
        "alerts.deviceClockAhead",
        "api-key-rotation",
        "connector.declaredZoneChanged",
        "connector.deviceClockDeviation",
        "data.rejected_uploads",
        "external.app",
        "external.operator",
        "glucose.compression_low_review",
        "glucose.predicted_low",
        "meal_matching.suggested_match",
        "membership.approved",
        "membership.denied",
        "membership.requested",
        "passkey.anonymous_login_request",
        "profile.raw_mmol_values",
        "sharing.link_rotated",
        "system.help_response",
        "system.instance_key_changed",
        "system.instance_key_changed_platform",
        "system.key_ring_unencrypted",
        "system.release_installed",
        "system.statistics_summary",
        "system.update_available",
        "team.renamed",
        "team.staff_joined",
        "team.staff_waiting",
        "tracker.alert",
        "tracker.unconfigured",
    ];

    /// <summary>A retired wire type and the migration that deleted or archived its stored rows.</summary>
    private static readonly Dictionary<string, string> RetiredTypes = new()
    {
        ["passkey.anonymous_login_request"] = "DeleteRetiredAnonymousLoginRequestNotices",
    };

    /// <summary>A retired wire type that no production code raised, so production stored no row, and why it went.</summary>
    private static readonly Dictionary<string, string> RetiredWithoutRows = new()
    {
        ["glucose.predicted_low"] =
            "raised only by a debug test endpoint removed before v0.1.3; production held no rows",
        ["system.help_response"] = "never raised; production held no rows",
        ["system.statistics_summary"] = "never raised; production held no rows",
        ["tracker.alert"] =
            "raised only by a debug test endpoint removed before v0.1.3; production held no rows",
        ["tracker.unconfigured"] = "never raised; production held no rows",
    };

    [Fact]
    public void EveryCreatedNoticeTypeCanBeRead()
    {
        Unreadable(RepoSources.Src, CallerSupplied, PassedThroughATuple).Should().BeEmpty(
            "the guard cannot tell whether a type it cannot read has a template");
    }

    [Fact]
    public void EveryCreatedNoticeTypeHasATemplate()
    {
        Unregistered(RepoSources.Src, Templates.Select(t => t.Type), PassedThroughATuple).Should().BeEmpty(
            "register the type in BuiltInNotificationTemplates and say whether it names a person");
    }

    [Fact]
    public void EveryListedMemberStillHasAnUnreadableType()
    {
        Stale(RepoSources.Src, CallerSupplied.Concat(PassedThroughATuple.Keys)).Should().BeEmpty(
            "a stale entry would silently cover a future creation in that member");
    }

    [Fact]
    public void EveryTemplateNamingAPersonIsDeclaredAndEveryDeclaredTypeHasOne()
    {
        Templates.Where(t => t.NamesSubject).Select(t => t.Type).Should().BeEquivalentTo(
            NotificationSubjectNaming.Pointers.Keys,
            "the template's statement and the catalogue the deletion reads are one fact");
    }

    [Fact]
    public void EveryRegisteredTypeHasAProducer()
    {
        WithoutProducer(RegisteredTypes(), RepoSources.Src).Should().BeEmpty(
            "a type nothing raises is a setting for a notice no one can get: raise it, or delete it from the enum and the registry");
    }

    [Fact]
    public void ATypeNamedOnlyByTheEnumAndTheRegistryHasNoProducer()
    {
        var sources = new[]
        {
            new SourceFile(EnumFile, "enum T { [EnumMember(Value = \"dead.type\")] Dead, [EnumMember(Value = \"member.type\")] Member, [EnumMember(Value = \"wire.type\")] Wire }"),
            new SourceFile(RegistryFile, "Type = InAppNotificationType.Dead.ToWireString(); \"wire.type\""),
            new SourceFile("src/API/A.cs", "class A { void M() { n.Create(InAppNotificationType.Member.ToWireString()); var t = \"wire.type\"; } }"),
        };

        WithoutProducer(["dead.type", "member.type", "wire.type"], sources).Should().Equal("dead.type");
    }

    [Fact]
    public void ATypeNamedOnlyInACommentHasNoProducer()
    {
        var sources = new[]
        {
            new SourceFile(EnumFile, "enum T { [EnumMember(Value = \"doc.type\")] Doc, [EnumMember(Value = \"line.type\")] Line, [EnumMember(Value = \"block.type\")] Block, [EnumMember(Value = \"real.type\")] Real }"),
            new SourceFile(
                "src/API/A.cs",
                "/// <summary>A notice of \"doc.type\", see <see cref=\"InAppNotificationType.Doc\"/>.</summary>\n"
                + "class A { // \"line.type\" InAppNotificationType.Line\n"
                + "/* \"block.type\" InAppNotificationType.Block */ "
                + "void M() { n.Create(\"real.type\"); } }"),
        };

        WithoutProducer(["doc.type", "line.type", "block.type", "real.type"], sources)
            .Should().Equal("doc.type", "line.type", "block.type");
    }

    [Fact]
    public void AMemberNameThatIsAPrefixOfAProducedMembersNameIsNotAProducer()
    {
        var sources = new[]
        {
            new SourceFile(EnumFile, "enum T { [EnumMember(Value = \"x.type\")] X, [EnumMember(Value = \"x.platform\")] XPlatform }"),
            new SourceFile("src/API/A.cs", "class A { void M() { n.Create(InAppNotificationType.XPlatform.ToWireString()); } }"),
        };

        WithoutProducer(["x.type", "x.platform"], sources).Should().Equal("x.type");
    }

    [Fact]
    public void EveryRegisteredTypeIsInTheKnownList()
    {
        NotKnown(RegisteredTypes(), KnownTypes).Should().BeEmpty(
            "add the type to KnownTypes so the list stays every type a release has registered");
    }

    [Fact]
    public void EveryKnownTypeTheRegistryNoLongerHoldsIsRetired()
    {
        Unretired(KnownTypes, RegisteredTypes(), RetiredTypes.Keys.Concat(RetiredWithoutRows.Keys)).Should().BeEmpty(
            "name the migration that deletes its stored rows in RetiredTypes, or say in RetiredWithoutRows that it stored none");
    }

    [Fact]
    public void EveryRetiredTypeNamesAMigrationThatMentionsIt()
    {
        MissingMigrations(RetiredTypes, RepoSources.Src).Should().BeEmpty(
            "a retired type's stored rows are cleaned up only by a migration that names the type");
    }

    [Fact]
    public void NoRetiredTypeIsStillRegistered()
    {
        StillRegistered(RetiredTypes.Keys.Concat(RetiredWithoutRows.Keys), RegisteredTypes()).Should().BeEmpty(
            "a retired type that is registered again is no longer retired");
    }

    [Fact]
    public void ARegisteredTypeMissingFromTheKnownListIsReported()
    {
        NotKnown(["a.type", "new.type"], ["a.type"]).Should().Equal("new.type");
    }

    [Fact]
    public void AKnownTypeTheRegistryLostWithoutARetiredEntryIsReported()
    {
        Unretired(["kept.type", "lost.type", "retired.type"], ["kept.type"], ["retired.type"])
            .Should().Equal("lost.type");
    }

    [Fact]
    public void ARetiredEntryNamingAMissingMigrationIsReported()
    {
        var sources = new[]
        {
            new SourceFile($"{MigrationsDirectory}20260101000000_RemovesFirst.cs", "DELETE ... 'first.type'"),
            new SourceFile($"{MigrationsDirectory}20260101000001_OnlyDesigned.Designer.cs", "'designed.type'"),
            new SourceFile("src/API/20260101000002_NotAMigration.cs", "'third.type'"),
        };
        var retired = new Dictionary<string, string>
        {
            ["first.type"] = "RemovesFirst",
            ["second.type"] = "NeverWritten",
            ["third.type"] = "NotAMigration",
            ["designed.type"] = "OnlyDesigned",
        };

        MissingMigrations(retired, sources).Should().Equal("second.type", "third.type", "designed.type");
    }

    [Fact]
    public void ARetiredEntryNamingAMigrationThatDoesNotMentionTheTypeIsReported()
    {
        var sources = new[]
        {
            new SourceFile($"{MigrationsDirectory}20260101000000_RemovesFirst.cs", "DELETE ... 'first.type'"),
        };
        var retired = new Dictionary<string, string>
        {
            ["first.type"] = "RemovesFirst",
            ["next.type"] = "RemovesFirst",
        };

        MissingMigrations(retired, sources).Should().Equal("next.type");
    }

    [Fact]
    public void ARetiredTypeThatIsRegisteredIsReported()
    {
        StillRegistered(["old.type", "gone.type"], ["old.type", "other.type"]).Should().Equal("old.type");
    }

    [Fact]
    public void RegisteringATypeTwiceIsRefused()
    {
        var registry = new NotificationTemplateRegistry();
        var template = new NotificationTemplate { Type = "x.type", Category = NotificationCategory.Informational, NamesSubject = false };
        registry.Register(template);

        var again = () => registry.Register(
            new NotificationTemplate { Type = "x.type", Category = NotificationCategory.Informational, NamesSubject = true });

        again.Should().Throw<InvalidOperationException>();
        registry.GetTemplate("x.type").Should().BeSameAs(template);
    }

    [Fact]
    public void AnUnregisteredLiteralConstantAndMethodResultAreReported()
    {
        var sources = Sources(
            "class A { const string Kept = \"kept.type\"; const string Lost = \"lost.type\"; "
            + "void M(IInAppNotificationService n) { "
            + "n.CreateNotificationAsync(\"u\", \"literal.type\", \"t\"); "
            + "n.CreateNotificationAsync(userId: \"u\", type: Kept, title: \"t\"); "
            + "n.CreateNotificationUnlessActiveAsync(\"u\", Lost, \"t\", \"s\"); "
            + "n.CreateNotificationAsync(\"u\", Pick(1), \"t\"); } "
            + "static string Pick(int i) => i > 0 ? \"first.type\" : Kept; }");

        Unregistered(sources, ["kept.type"], new()).Should().Equal(
            "literal.type", "lost.type", "first.type");
    }

    [Fact]
    public void AnEnumMembersWireStringIsReadAndReportedUnlessRegistered()
    {
        var sources = Sources(
            "enum T { [EnumMember(Value = \"kept.type\")] Kept, [EnumMember(Value = \"lost.type\")] Lost } "
            + "class A { void M(IInAppNotificationService n) { "
            + "n.CreateNotificationAsync(\"u\", T.Kept.ToWireString(), \"t\"); "
            + "n.CreateNotificationAsync(\"u\", T.Lost.ToWireString(), \"t\"); } }");

        Unregistered(sources, ["kept.type"], new()).Should().Equal("lost.type");
        Unreadable(sources, [], new()).Should().BeEmpty();
    }

    [Fact]
    public void APrivateMethodsParameterIsFollowedToItsCallersInTheFile()
    {
        var sources = Sources(
            "class A { const string Seen = \"seen.type\"; "
            + "void M(IInAppNotificationService n) { Tell(n, Seen); this.Tell(n, \"other.type\"); } "
            + "private void Tell(IInAppNotificationService n, string type) { n.CreateNotificationAsync(\"u\", type, \"t\"); } }");

        Unregistered(sources, ["seen.type"], new()).Should().Equal("other.type");
    }

    [Fact]
    public void ANonPrivateMethodsParameterIsReportedUnreadableForItsCallersMayBeElsewhere()
    {
        var sources = Sources(
            "class A { void M(IInAppNotificationService n) { Tell(n, \"seen.type\"); } "
            + "public void Tell(IInAppNotificationService n, string type) { n.CreateNotificationAsync(\"u\", type, \"t\"); } }");

        Unreadable(sources, [], new()).Should().Equal($"{FilePath}: A.Tell");
    }

    [Fact]
    public void ATypeTheScanCannotReadIsReportedUnlessListed()
    {
        var sources = Sources(
            "class A { void M(IInAppNotificationService n, Req r) { n.CreateNotificationAsync(\"u\", r.Type, \"t\"); } }");

        Unreadable(sources, [], new()).Should().Equal($"{FilePath}: A.M");
        Unreadable(sources, [$"{FilePath}: A.M"], new()).Should().BeEmpty();
    }

    [Fact]
    public void AListedMemberHasItsListedConstantsChecked()
    {
        var sources = Sources(
            "class A { const string Seen = \"seen.type\"; const string Missed = \"missed.type\"; "
            + "void M(IInAppNotificationService n, Req r) { n.CreateNotificationAsync(\"u\", r.Type, \"t\"); } }");
        var listed = new Dictionary<string, string[]> { [$"{FilePath}: A.M"] = ["A.Seen", "A.Missed"] };

        Unregistered(sources, ["seen.type"], listed).Should().Equal("missed.type");
    }

    [Fact]
    public void AListedMemberWithNothingUnreadableIsStale()
    {
        var sources = Sources(
            "class A { void M(IInAppNotificationService n) { n.CreateNotificationAsync(\"u\", \"x.type\", \"t\"); } }");

        Stale(sources, [$"{FilePath}: A.M", $"{FilePath}: A.Gone"]).Should().Equal($"{FilePath}: A.M", $"{FilePath}: A.Gone");
    }

    [Fact]
    public void AHelperOfTheSameNameThatIsNotCalledOnAServiceIsNotACreation()
    {
        var sources = Sources(
            "class A { void M() { CreateNotificationAsync(1, 2); } "
            + "void CreateNotificationAsync(int night, int count) { } }");

        Unregistered(sources, [], new()).Should().BeEmpty();
        Unreadable(sources, [], new()).Should().BeEmpty();
    }

    private const string EnumFile = "src/Core/Nocturne.Core.Models/InAppNotificationType.cs";

    private const string CatalogueFile = "src/Core/Nocturne.Core.Models/NotificationSubjectNaming.cs";

    private const string RegistryFile = "src/API/Nocturne.API/Services/NotificationTemplates/BuiltInNotificationTemplates.cs";

    private static Dictionary<string, string> EnumMembersOf(IEnumerable<SourceFile> sources) =>
        sources.Where(file => file.Path == EnumFile)
            .SelectMany(file => file.Tree.GetRoot().DescendantNodes().OfType<EnumMemberDeclarationSyntax>())
            .ToDictionary(
                member => member.AttributeLists.SelectMany(l => l.Attributes)
                    .Single(a => a.Name.ToString() == "EnumMember")
                    .ArgumentList!.Arguments.Single().Expression.ToString().Trim('"'),
                member => member.Identifier.Text);

    private static List<string> WithoutProducer(IEnumerable<string> types, IReadOnlyList<SourceFile> sources)
    {
        var members = EnumMembersOf(sources);
        var literals = new HashSet<string>(StringComparer.Ordinal);
        var produced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in sources.Where(f => f.Path != EnumFile && f.Path != RegistryFile && f.Path != CatalogueFile))
        {
            foreach (var node in file.Tree.GetRoot().DescendantNodes())
            {
                if (node is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
                    literals.Add(literal.Token.ValueText);
                else if (node is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "InAppNotificationType" } } access)
                    produced.Add(access.Name.Identifier.Text);
            }
        }

        return types
            .Where(type => !literals.Contains(type) && !(members.TryGetValue(type, out var member) && produced.Contains(member)))
            .ToList();
    }

    private static string[] RegisteredTypes() => [.. Templates.Select(t => t.Type)];

    private static List<string> NotKnown(IEnumerable<string> registered, IEnumerable<string> known) =>
        registered.Except(known).ToList();

    private static List<string> Unretired(
        IEnumerable<string> known, IEnumerable<string> registered, IEnumerable<string> retired) =>
        known.Except(registered).Except(retired).ToList();

    private static List<string> StillRegistered(IEnumerable<string> retired, IEnumerable<string> registered) =>
        retired.Intersect(registered).ToList();

    private static List<string> MissingMigrations(
        IReadOnlyDictionary<string, string> retired, IEnumerable<SourceFile> sources)
    {
        var migrations = sources
            .Where(file => file.Path.StartsWith(MigrationsDirectory, StringComparison.Ordinal))
            .Select(file => (Name: file.Path[MigrationsDirectory.Length..], file.Text))
            .Where(file => !file.Name.Contains('/') && file.Name.EndsWith(".cs", StringComparison.Ordinal))
            .Select(file => (Name: file.Name[..^".cs".Length], file.Text))
            .ToList();

        return retired
            .Where(entry => !migrations.Any(migration =>
                migration.Name.EndsWith($"_{entry.Value}", StringComparison.Ordinal)
                && migration.Name[..^(entry.Value.Length + 1)].All(char.IsAsciiDigit)
                && migration.Text.Contains($"'{entry.Key}'", StringComparison.Ordinal)))
            .Select(entry => entry.Key)
            .ToList();
    }

    private const string FilePath = "src/API/A.cs";

    private static IReadOnlyList<SourceFile> Sources(string code) => [new SourceFile(FilePath, code)];

    private static List<string> Unreadable(
        IReadOnlyList<SourceFile> sources, IEnumerable<string> callerSupplied, Dictionary<string, string[]> passedThrough) =>
        Creations(sources)
            .Where(c => c.Types.Contains(null)
                        && !callerSupplied.Contains(c.Site)
                        && !passedThrough.ContainsKey(c.Site))
            .Select(c => c.Site)
            .Distinct()
            .ToList();

    private static List<string> Unregistered(
        IReadOnlyList<SourceFile> sources, IEnumerable<string> registered, Dictionary<string, string[]> passedThrough)
    {
        var reader = new TypeReader(sources);
        return Creations(sources)
            .SelectMany(c => c.Types.Where(t => t is not null).Select(t => t!)
                .Concat(passedThrough.GetValueOrDefault(c.Site, []).Select(reader.Constant)))
            .Except(registered)
            .Distinct()
            .ToList();
    }

    private static List<string> Stale(IReadOnlyList<SourceFile> sources, IEnumerable<string> listed)
    {
        var unreadable = Creations(sources).Where(c => c.Types.Contains(null)).Select(c => c.Site).ToHashSet();
        return listed.Where(site => !unreadable.Contains(site)).ToList();
    }

    private sealed record Creation(string Site, IReadOnlyList<string?> Types);

    private static List<Creation> Creations(IReadOnlyList<SourceFile> sources)
    {
        var reader = new TypeReader(sources);
        return sources
            .SelectMany(file => file.Tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(IsNoticeCreation)
                .Select(call => new Creation(
                    $"{file.Path}: {EnclosingMember.Of(call)}",
                    TypeArgument(call) is { } type ? [.. reader.Read(type)] : [null])))
            .ToList();
    }

    private static bool IsNoticeCreation(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax member => CreateMethods.Contains(member.Name.Identifier.ValueText),
        MemberBindingExpressionSyntax binding => CreateMethods.Contains(binding.Name.Identifier.ValueText),
        _ => false,
    };

    private static ExpressionSyntax? TypeArgument(InvocationExpressionSyntax call)
    {
        var arguments = call.ArgumentList.Arguments;
        return arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "type")?.Expression
               ?? (arguments.ElementAtOrDefault(1) is { NameColon: null } positional ? positional.Expression : null);
    }

    private sealed class TypeReader
    {
        private const int MaxDepth = 6;

        private readonly Dictionary<(string Owner, string Name), string> _constants;
        private readonly Dictionary<(string Enum, string Member), string> _wireNames;

        public TypeReader(IReadOnlyList<SourceFile> sources)
        {
            _wireNames = sources
                .SelectMany(file => file.Tree.GetRoot().DescendantNodes().OfType<EnumMemberDeclarationSyntax>())
                .Select(member => (
                    Key: (Enum: ((EnumDeclarationSyntax)member.Parent!).Identifier.ValueText, Member: member.Identifier.ValueText),
                    Value: member.AttributeLists
                        .SelectMany(list => list.Attributes)
                        .Where(attribute => attribute.Name.ToString() == "EnumMember")
                        .SelectMany(attribute => attribute.ArgumentList?.Arguments ?? [])
                        .Where(argument => argument.NameEquals?.Name.Identifier.ValueText == "Value"
                                           && argument.Expression is LiteralExpressionSyntax)
                        .Select(argument => ((LiteralExpressionSyntax)argument.Expression).Token.ValueText)
                        .FirstOrDefault()))
                .Where(entry => entry.Value is not null)
                .GroupBy(entry => entry.Key)
                .ToDictionary(g => g.Key, g => g.First().Value!);

            _constants = sources
                .SelectMany(file => file.Tree.GetRoot().DescendantNodes().OfType<FieldDeclarationSyntax>()
                    .Where(field => field.Modifiers.Any(SyntaxKind.ConstKeyword))
                    .SelectMany(field => field.Declaration.Variables
                        .Where(v => v.Initializer?.Value is LiteralExpressionSyntax literal
                                    && literal.IsKind(SyntaxKind.StringLiteralExpression))
                        .Select(v => (
                            Key: (Owner: OwnerOf(field), Name: v.Identifier.ValueText),
                            Value: ((LiteralExpressionSyntax)v.Initializer!.Value).Token.ValueText))))
                .GroupBy(c => c.Key)
                .ToDictionary(g => g.Key, g => g.First().Value);
        }

        public string Constant(string reference)
        {
            var parts = reference.Split('.');
            return _constants.TryGetValue((parts[0], parts[1]), out var value) ? value
                : _wireNames.TryGetValue((parts[0], parts[1]), out var wire) ? wire
                : throw new InvalidOperationException($"{reference} is not a string constant or an enum member with a wire value under src.");
        }

        public IEnumerable<string?> Read(ExpressionSyntax expression, int depth = 0)
        {
            if (depth > MaxDepth)
                return [null];

            switch (expression)
            {
                case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                    return [literal.Token.ValueText];
                case ParenthesizedExpressionSyntax parenthesized:
                    return Read(parenthesized.Expression, depth);
                case ConditionalExpressionSyntax conditional:
                    return Read(conditional.WhenTrue, depth).Concat(Read(conditional.WhenFalse, depth));
                case SwitchExpressionSyntax switched:
                    return switched.Arms.SelectMany(arm => Read(arm.Expression, depth));
                case IdentifierNameSyntax name:
                    return ReadName(name, depth);
                case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax owner } member:
                    return [_constants.GetValueOrDefault((owner.Identifier.ValueText, member.Name.Identifier.ValueText))];
                case InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax
                    {
                        Name.Identifier.ValueText: "ToWireString",
                        Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax enumName } member,
                    },
                }:
                    return [_wireNames.GetValueOrDefault((enumName.Identifier.ValueText, member.Name.Identifier.ValueText))];
                case InvocationExpressionSyntax { Expression: IdentifierNameSyntax method }:
                    return ReadReturns(method, depth);
                default:
                    return [null];
            }
        }

        private IEnumerable<string?> ReadName(IdentifierNameSyntax name, int depth)
        {
            var id = name.Identifier.ValueText;
            if (_constants.TryGetValue((OwnerOf(name), id), out var constant))
                return [constant];

            var method = name.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
            var index = method?.ParameterList.Parameters.ToList().FindIndex(p => p.Identifier.ValueText == id) ?? -1;
            if (method is null || index < 0 || !method.Modifiers.Any(SyntaxKind.PrivateKeyword))
                return [null];

            var callers = name.SyntaxTree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(c => CalledName(c) == method.Identifier.ValueText)
                .ToList();

            return callers.Count == 0
                ? [null]
                : callers.SelectMany(c => ArgumentFor(c, id, index) is { } argument ? Read(argument, depth + 1) : [null]);
        }

        private static string? CalledName(InvocationExpressionSyntax call) => call.Expression switch
        {
            IdentifierNameSyntax name => name.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => member.Name.Identifier.ValueText,
            _ => null,
        };

        private IEnumerable<string?> ReadReturns(IdentifierNameSyntax method, int depth)
        {
            var declarations = method.SyntaxTree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Where(m => m.Identifier.ValueText == method.Identifier.ValueText)
                .ToList();
            if (declarations.Count == 0)
                return [null];

            return declarations.SelectMany(m => m.ExpressionBody is { } body
                ? Read(body.Expression, depth + 1)
                : (m.Body?.DescendantNodes().OfType<ReturnStatementSyntax>() ?? [])
                    .SelectMany(r => r.Expression is { } returned ? Read(returned, depth + 1) : [null]));
        }

        private static ExpressionSyntax? ArgumentFor(InvocationExpressionSyntax call, string parameter, int index)
        {
            var arguments = call.ArgumentList.Arguments;
            return arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == parameter)?.Expression
                   ?? (arguments.ElementAtOrDefault(index) is { NameColon: null } positional ? positional.Expression : null);
        }

        private static string OwnerOf(SyntaxNode node) =>
            node.Ancestors().OfType<BaseTypeDeclarationSyntax>().First().Identifier.ValueText;
    }
}
