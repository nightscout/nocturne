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
/// The scan reads the bound sources. A creation is a call the model binds to a create method of
/// <c>IInAppNotificationService</c>. It follows the type argument through a constant (however it is
/// spelt), an enum member's wire string, the returns of a method declared under <c>src</c> and the
/// parameter of a private method to its callers in its type. A producer is a string literal or a name
/// the model binds to a member of the notice enum. A type it cannot read is reported, unless the member
/// is listed as taking its type from the caller or as passing it through a path the scan cannot
/// follow, in which case the listed constants are checked instead and a new type passed that way is
/// not seen.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NotificationTypeGuardTests
{
    private static readonly HashSet<string> CreateMethods =
        ["CreateNotificationAsync", "CreateNotificationUnlessActiveAsync"];

    private const string NoticeService = "Nocturne.Core.Contracts.Notifications.IInAppNotificationService";

    private const string NoticeEnum = "Nocturne.Core.Models.InAppNotificationType";

    private static readonly Lazy<NoticeScan> SrcScan = new(
        () => new NoticeScan(RepoCompilation.Under("src"), [.. RepoSources.Src.Select(file => file.Tree)], NoticeEnum));

    private static readonly HashSet<string> CallerSupplied =
    [
        "src/API/Nocturne.API/Controllers/V4/Monitoring/NotificationsController.cs: NotificationsController.CreateNotification",
    ];

    private static readonly Dictionary<string, string[]> PassedThroughATuple = new()
    {
        ["src/API/Nocturne.API/Services/Platform/Releases/ReleaseNoticeJob.cs: ReleaseNoticeJob.NotifyOwnerAsync"] =
            ["InAppNotificationType.SystemUpdateAvailable", "InAppNotificationType.SystemReleaseInstalled"],
        ["src/API/Nocturne.API/Services/Platform/InstanceKey/InstanceKeyChangeService.cs: InstanceKeyChangeService.NotifyAsync"] =
            ["InAppNotificationType.SystemInstanceKeyChanged", "InAppNotificationType.SystemInstanceKeyChangedPlatform"],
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
    public void EveryCreationAndProducerBinds()
    {
        SrcScan.Value.Unbound.Should().BeEmpty("a call or a name the scan cannot bind may be a notice's");
    }

    [Fact]
    public void EveryCreatedNoticeTypeCanBeRead()
    {
        Unreadable(SrcScan.Value, CallerSupplied, PassedThroughATuple).Should().BeEmpty(
            "the guard cannot tell whether a type it cannot read has a template");
    }

    [Fact]
    public void EveryCreatedNoticeTypeHasATemplate()
    {
        Unregistered(SrcScan.Value, Templates.Select(t => t.Type), PassedThroughATuple).Should().BeEmpty(
            "register the type in BuiltInNotificationTemplates and say whether it names a person");
    }

    [Fact]
    public void EveryListedMemberStillHasAnUnreadableType()
    {
        Stale(SrcScan.Value, CallerSupplied.Concat(PassedThroughATuple.Keys)).Should().BeEmpty(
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
        WithoutProducer(RegisteredTypes(), SrcScan.Value).Should().BeEmpty(
            "a type nothing raises is a setting for a notice no one can get: raise it, or delete it from the enum and the registry");
    }

    [Fact]
    public void ATypeNamedOnlyByTheEnumAndTheRegistryHasNoProducer()
    {
        var scan = ScanOf(
            (EnumFile, "enum T { [EnumMember(Value = \"dead.type\")] Dead, [EnumMember(Value = \"member.type\")] Member, [EnumMember(Value = \"wire.type\")] Wire }"),
            (RegistryFile, "class R { string Type = T.Dead.ToWireString(); string Other = \"wire.type\"; }"),
            (FilePath, "class A { void M(IInAppNotificationService n) { n.CreateNotificationAsync(\"u\", T.Member.ToWireString(), \"t\"); var t = \"wire.type\"; } }"));

        scan.Unbound.Should().BeEmpty();
        WithoutProducer(["dead.type", "member.type", "wire.type"], scan).Should().Equal("dead.type");
    }

    [Fact]
    public void ATypeNamedOnlyInACommentHasNoProducer()
    {
        var scan = ScanOf(
            (EnumFile, "enum T { [EnumMember(Value = \"doc.type\")] Doc, [EnumMember(Value = \"line.type\")] Line, [EnumMember(Value = \"block.type\")] Block, [EnumMember(Value = \"real.type\")] Real }"),
            (FilePath,
                "/// <summary>A notice of \"doc.type\", see <see cref=\"T.Doc\"/>.</summary>\n"
                + "class A { // \"line.type\" T.Line\n"
                + "/* \"block.type\" T.Block */ "
                + "object M() => \"real.type\"; }"));

        scan.Unbound.Should().BeEmpty();
        WithoutProducer(["doc.type", "line.type", "block.type", "real.type"], scan)
            .Should().Equal("doc.type", "line.type", "block.type");
    }

    [Fact]
    public void AMemberNameThatIsAPrefixOfAProducedMembersNameIsNotAProducer()
    {
        var scan = ScanOf(
            (EnumFile, "enum T { [EnumMember(Value = \"x.type\")] X, [EnumMember(Value = \"x.platform\")] XPlatform }"),
            (FilePath, "class A { object M() => T.XPlatform.ToWireString(); }"));

        WithoutProducer(["x.type", "x.platform"], scan).Should().Equal("x.type");
    }

    [Fact]
    public void AMemberSpeltThroughAnAliasAStaticImportOrItsFullNameIsAProducer()
    {
        var scan = ScanOf(
            "N.T",
            (EnumFile, "namespace N { enum T { [EnumMember(Value = \"aliased.type\")] Aliased, [EnumMember(Value = \"imported.type\")] Imported, [EnumMember(Value = \"full.type\")] Full } }"),
            (FilePath, "using E = N.T;\nusing static N.T;\nclass A { object M() => (E.Aliased, Imported, global::N.T.Full); }"));

        scan.Unbound.Should().BeEmpty();
        WithoutProducer(["aliased.type", "imported.type", "full.type"], scan).Should().BeEmpty();
    }

    [Fact]
    public void AMemberOfAnotherEnumOfTheSameNameIsNotAProducer()
    {
        var scan = ScanOf(
            "Real.InAppNotificationType",
            (EnumFile, "namespace Real { enum InAppNotificationType { [EnumMember(Value = \"x.type\")] X } }"),
            (FilePath, "namespace Other { enum InAppNotificationType { X } class A { object M() => InAppNotificationType.X; } }"));

        scan.Unbound.Should().BeEmpty();
        WithoutProducer(["x.type"], scan).Should().Equal("x.type");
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
        var scan = Sources(
            "class A { const string Kept = \"kept.type\"; const string Lost = \"lost.type\"; "
            + "void M(IInAppNotificationService n) { "
            + "n.CreateNotificationAsync(\"u\", \"literal.type\", \"t\"); "
            + "n.CreateNotificationAsync(userId: \"u\", type: Kept, title: \"t\"); "
            + "n.CreateNotificationUnlessActiveAsync(\"u\", Lost, \"t\", \"s\"); "
            + "n.CreateNotificationAsync(\"u\", Pick(1), \"t\"); } "
            + "static string Pick(int i) => i > 0 ? \"first.type\" : Kept; }");

        scan.Unbound.Should().BeEmpty();
        Unregistered(scan, ["kept.type"], new()).Should().Equal(
            "literal.type", "lost.type", "first.type");
    }

    [Fact]
    public void AnEnumMembersWireStringIsReadAndReportedUnlessRegistered()
    {
        var scan = Sources(
            "enum T { [EnumMember(Value = \"kept.type\")] Kept, [EnumMember(Value = \"lost.type\")] Lost } "
            + "class A { void M(IInAppNotificationService n) { "
            + "n.CreateNotificationAsync(\"u\", T.Kept.ToWireString(), \"t\"); "
            + "n.CreateNotificationAsync(\"u\", T.Lost.ToWireString(), \"t\"); } }");

        Unregistered(scan, ["kept.type"], new()).Should().Equal("lost.type");
        Unreadable(scan, [], new()).Should().BeEmpty();
    }

    [Fact]
    public void ATypeSpeltThroughAnAliasAStaticImportOrAFullNameIsRead()
    {
        var scan = Sources(
            "using K = N.Kinds;\nusing static N.Kinds;\n"
            + "namespace N { static class Kinds { public const string Aliased = \"aliased.type\"; public const string Imported = \"imported.type\"; "
            + "public const string Full = \"full.type\"; public const string Wire = \"wire.type\"; } "
            + "enum T { [EnumMember(Value = \"enum.type\")] Member } }\n"
            + "class A { void M(IInAppNotificationService n) { "
            + "n.CreateNotificationAsync(\"u\", K.Aliased, \"t\"); "
            + "n.CreateNotificationAsync(\"u\", Imported, \"t\"); "
            + "n.CreateNotificationAsync(\"u\", global::N.Kinds.Full, \"t\"); "
            + "n.CreateNotificationAsync(\"u\", global::N.T.Member.ToWireString(), \"t\"); } }");

        scan.Unbound.Should().BeEmpty();
        Unreadable(scan, [], new()).Should().BeEmpty();
        Unregistered(scan, [], new()).Should().Equal("aliased.type", "imported.type", "full.type", "enum.type");
    }

    [Fact]
    public void AParameterThatShadowsAConstantIsNotReadAsTheConstant()
    {
        var scan = Sources(
            "class A { const string Kind = \"kept.type\"; "
            + "public void M(IInAppNotificationService n, string Kind) { n.CreateNotificationAsync(\"u\", Kind, \"t\"); } }");

        Unreadable(scan, [], new()).Should().Equal($"{FilePath}: A.M");
    }

    [Fact]
    public void APrivateMethodsParameterIsFollowedToItsCallersInTheFile()
    {
        var scan = Sources(
            "class A { const string Seen = \"seen.type\"; "
            + "void M(IInAppNotificationService n) { Tell(n, Seen); this.Tell(n, \"other.type\"); } "
            + "private void Tell(IInAppNotificationService n, string type) { n.CreateNotificationAsync(\"u\", type, \"t\"); } }");

        Unregistered(scan, ["seen.type"], new()).Should().Equal("other.type");
    }

    [Fact]
    public void ANonPrivateMethodsParameterIsReportedUnreadableForItsCallersMayBeElsewhere()
    {
        var scan = Sources(
            "class A { void M(IInAppNotificationService n) { Tell(n, \"seen.type\"); } "
            + "public void Tell(IInAppNotificationService n, string type) { n.CreateNotificationAsync(\"u\", type, \"t\"); } }");

        Unreadable(scan, [], new()).Should().Equal($"{FilePath}: A.Tell");
    }

    [Fact]
    public void ATypeTheScanCannotReadIsReportedUnlessListed()
    {
        var scan = Sources(
            "class Req { public string Type = \"\"; } "
            + "class A { void M(IInAppNotificationService n, Req r) { n.CreateNotificationAsync(\"u\", r.Type, \"t\"); } }");

        Unreadable(scan, [], new()).Should().Equal($"{FilePath}: A.M");
        Unreadable(scan, [$"{FilePath}: A.M"], new()).Should().BeEmpty();
    }

    [Fact]
    public void AListedMemberHasItsListedConstantsChecked()
    {
        var scan = Sources(
            "class Req { public string Type = \"\"; } "
            + "class A { const string Seen = \"seen.type\"; const string Missed = \"missed.type\"; "
            + "void M(IInAppNotificationService n, Req r) { n.CreateNotificationAsync(\"u\", r.Type, \"t\"); } }");
        var listed = new Dictionary<string, string[]> { [$"{FilePath}: A.M"] = ["A.Seen", "A.Missed"] };

        Unregistered(scan, ["seen.type"], listed).Should().Equal("missed.type");
    }

    [Fact]
    public void AListedMemberWithNothingUnreadableIsStale()
    {
        var scan = Sources(
            "class A { void M(IInAppNotificationService n) { n.CreateNotificationAsync(\"u\", \"x.type\", \"t\"); } }");

        Stale(scan, [$"{FilePath}: A.M", $"{FilePath}: A.Gone"]).Should().Equal($"{FilePath}: A.M", $"{FilePath}: A.Gone");
    }

    [Fact]
    public void AHelperOfTheSameNameThatIsNotCalledOnAServiceIsNotACreation()
    {
        var scan = Sources(
            "class A { void M() { CreateNotificationAsync(1, 2); } "
            + "void CreateNotificationAsync(int night, int count) { } }");

        scan.Unbound.Should().BeEmpty();
        Unregistered(scan, [], new()).Should().BeEmpty();
        Unreadable(scan, [], new()).Should().BeEmpty();
    }

    [Fact]
    public void ACreationTheScanCannotBindIsReported()
    {
        Sources("class A { void M(Missing n) { n.CreateNotificationAsync(\"u\", \"x.type\", \"t\"); } }")
            .Unbound.Should().NotBeEmpty();
    }

    private const string EnumFile = "src/Core/Nocturne.Core.Models/InAppNotificationType.cs";

    private const string CatalogueFile = "src/Core/Nocturne.Core.Models/NotificationSubjectNaming.cs";

    private const string RegistryFile = "src/API/Nocturne.API/Services/NotificationTemplates/BuiltInNotificationTemplates.cs";

    private static List<string> WithoutProducer(IEnumerable<string> types, NoticeScan scan)
    {
        var members = scan.WireNames();
        return types
            .Where(type => !scan.Literals.Contains(type)
                           && !(members.TryGetValue(type, out var member) && scan.ProducedMembers.Contains(member)))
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

    private const string Support = """
        global using System.Runtime.Serialization;
        global using Nocturne.Core.Contracts.Notifications;
        static class WireStrings { public static string ToWireString(this System.Enum value) => ""; }
        """;

    private static NoticeScan Sources(string code) => ScanOf((FilePath, code));

    private static NoticeScan ScanOf(params (string Path, string Source)[] files) => ScanOf("T", files);

    /// <summary>A scan of inline files, each at its path, with <paramref name="noticeEnum"/> as the notice enum.</summary>
    private static NoticeScan ScanOf(string noticeEnum, params (string Path, string Source)[] files)
    {
        var compilation = RepoCompilation.OfSnippets([("src/Support.cs", Support), .. files]);
        return new NoticeScan(compilation, [.. compilation.SyntaxTrees.TakeLast(files.Length)], noticeEnum);
    }

    private static List<string> Unreadable(
        NoticeScan scan, IEnumerable<string> callerSupplied, Dictionary<string, string[]> passedThrough) =>
        scan.Creations
            .Where(c => c.Types.Contains(null)
                        && !callerSupplied.Contains(c.Site)
                        && !passedThrough.ContainsKey(c.Site))
            .Select(c => c.Site)
            .Distinct()
            .ToList();

    private static List<string> Unregistered(
        NoticeScan scan, IEnumerable<string> registered, Dictionary<string, string[]> passedThrough) =>
        scan.Creations
            .SelectMany(c => c.Types.Where(t => t is not null).Select(t => t!)
                .Concat(passedThrough.GetValueOrDefault(c.Site, []).Select(scan.Constant)))
            .Except(registered)
            .Distinct()
            .ToList();

    private static List<string> Stale(NoticeScan scan, IEnumerable<string> listed)
    {
        var unreadable = scan.Creations.Where(c => c.Types.Contains(null)).Select(c => c.Site).ToHashSet();
        return listed.Where(site => !unreadable.Contains(site)).ToList();
    }

    private sealed record Creation(string Site, IReadOnlyList<string?> Types);

    private sealed class NoticeScan
    {
        private const int MaxDepth = 6;

        private readonly CSharpCompilation _compilation;
        private readonly string _noticeEnum;

        public NoticeScan(CSharpCompilation compilation, IReadOnlyList<SyntaxTree> trees, string noticeEnum)
        {
            _compilation = compilation;
            _noticeEnum = noticeEnum;

            var notices = compilation.GetTypeByMetadataName(noticeEnum);
            var memberNames = notices?.GetMembers().OfType<IFieldSymbol>().Select(field => field.Name).ToHashSet(StringComparer.Ordinal) ?? [];
            var excluded = (notices?.DeclaringSyntaxReferences.Select(reference => reference.SyntaxTree.FilePath) ?? [])
                .Append(RegistryFile).Append(CatalogueFile).ToHashSet(StringComparer.Ordinal);

            foreach (var tree in trees)
            {
                var text = tree.GetText().ToString();
                if (CreateMethods.Any(method => text.Contains(method, StringComparison.Ordinal)))
                    ReadCreations(tree);
                if (!excluded.Contains(tree.FilePath))
                    ReadProducers(tree, notices, memberNames.Any(name => text.Contains(name, StringComparison.Ordinal)) ? memberNames : []);
            }
        }

        public List<Creation> Creations { get; } = [];

        public List<string> Unbound { get; } = [];

        public HashSet<string> Literals { get; } = new(StringComparer.Ordinal);

        public HashSet<string> ProducedMembers { get; } = new(StringComparer.Ordinal);

        /// <summary>The member of the notice enum each wire string names.</summary>
        public Dictionary<string, string> WireNames() =>
            (_compilation.GetTypeByMetadataName(_noticeEnum)?.GetMembers().OfType<IFieldSymbol>() ?? [])
                .Where(field => WireOf(field) is not null)
                .ToDictionary(field => WireOf(field)!, field => field.Name);

        /// <summary>The value of a listed <c>Type.Member</c>: a string constant, or an enum member's wire string.</summary>
        public string Constant(string reference)
        {
            var parts = reference.Split('.');
            var fields = _compilation.GetSymbolsWithName(parts[0], SymbolFilter.Type)
                .OfType<INamedTypeSymbol>()
                .SelectMany(type => type.GetMembers(parts[1]).OfType<IFieldSymbol>())
                .ToList();

            return fields is [{ ConstantValue: string value }] ? value
                : fields is [{ ContainingType.TypeKind: TypeKind.Enum } member] && WireOf(member) is { } wire ? wire
                : throw new InvalidOperationException($"{reference} is not a string constant or an enum member with a wire value under src.");
        }

        private void ReadCreations(SyntaxTree tree)
        {
            var model = _compilation.GetSemanticModel(tree);
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (!CreateMethods.Contains(CalledName(call) ?? ""))
                    continue;

                if (model.Bound(call) is not IMethodSymbol method)
                {
                    Unbound.Add($"{tree.FilePath}:{call.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {call.Expression}");
                    continue;
                }

                if (!IsNoticeCreation(method))
                    continue;

                var type = method.Parameters.FirstOrDefault(parameter => parameter.Name == "type") is { } parameter
                    ? ArgumentFor(call.ArgumentList, method, parameter)
                    : null;
                Creations.Add(new Creation($"{tree.FilePath}: {EnclosingMember.Of(call)}", type is null ? [null] : [.. Read(model, type, 0)]));
            }
        }

        private void ReadProducers(SyntaxTree tree, INamedTypeSymbol? notices, IReadOnlySet<string> memberNames)
        {
            var model = memberNames.Count > 0 ? _compilation.GetSemanticModel(tree) : null;
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                if (node is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
                    Literals.Add(literal.Token.ValueText);
                else if (model is not null && node is IdentifierNameSyntax name && memberNames.Contains(name.Identifier.ValueText))
                {
                    var symbol = model.Bound(name);
                    if (symbol is IFieldSymbol field && SymbolEqualityComparer.Default.Equals(field.ContainingType, notices))
                        ProducedMembers.Add(field.Name);
                    else if (symbol is null)
                        Unbound.Add($"{tree.FilePath}:{name.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {name}");
                }
            }
        }

        private static bool IsNoticeCreation(IMethodSymbol method) =>
            CreateMethods.Contains(method.Name)
            && method.ContainingType.AllInterfaces.Prepend(method.ContainingType)
                .Any(type => type.OriginalDefinition.ToDisplayString() == NoticeService);

        private IEnumerable<string?> Read(SemanticModel model, ExpressionSyntax expression, int depth)
        {
            if (depth > MaxDepth)
                return [null];

            if (model.GetConstantValue(expression) is { HasValue: true, Value: string constant })
                return [constant];

            return expression switch
            {
                ParenthesizedExpressionSyntax parenthesized => Read(model, parenthesized.Expression, depth),
                ConditionalExpressionSyntax conditional => Read(model, conditional.WhenTrue, depth).Concat(Read(model, conditional.WhenFalse, depth)),
                SwitchExpressionSyntax switched => switched.Arms.SelectMany(arm => Read(model, arm.Expression, depth)),
                InvocationExpressionSyntax call => ReadCall(model, call, depth),
                _ when model.Bound(expression) is IParameterSymbol parameter => ReadParameter(parameter, depth),
                _ => [null],
            };
        }

        /// <summary>An enum member's wire string, or the returns of a method declared in the compilation.</summary>
        private IEnumerable<string?> ReadCall(SemanticModel model, InvocationExpressionSyntax call, int depth)
        {
            if (model.Bound(call) is not IMethodSymbol method)
                return [null];

            if ((method.ReducedFrom ?? method).Name == "ToWireString")
            {
                var receiver = method.ReducedFrom is not null
                    ? (call.Expression as MemberAccessExpressionSyntax)?.Expression
                    : call.ArgumentList.Arguments.FirstOrDefault()?.Expression;
                return [receiver is not null && model.Bound(receiver) is IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } member ? WireOf(member) : null];
            }

            var declarations = (method.ReducedFrom ?? method).OriginalDefinition.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()).ToList();
            if (declarations.Count == 0)
                return [null];

            return declarations.SelectMany(declaration =>
            {
                var declared = _compilation.GetSemanticModel(declaration.SyntaxTree);
                return declaration switch
                {
                    BaseMethodDeclarationSyntax { ExpressionBody: { } body } => Read(declared, body.Expression, depth + 1),
                    LocalFunctionStatementSyntax { ExpressionBody: { } body } => Read(declared, body.Expression, depth + 1),
                    BaseMethodDeclarationSyntax { Body: { } block } => Returns(declared, block, depth),
                    LocalFunctionStatementSyntax { Body: { } block } => Returns(declared, block, depth),
                    _ => [null],
                };
            });
        }

        private IEnumerable<string?> Returns(SemanticModel model, BlockSyntax block, int depth) =>
            block.DescendantNodes().OfType<ReturnStatementSyntax>()
                .SelectMany(statement => statement.Expression is { } returned ? Read(model, returned, depth + 1) : [null]);

        /// <summary>The arguments the callers of a private method pass it: they are all in its type's declarations.</summary>
        private IEnumerable<string?> ReadParameter(IParameterSymbol parameter, int depth)
        {
            if (parameter.ContainingSymbol is not IMethodSymbol { DeclaredAccessibility: Accessibility.Private, MethodKind: MethodKind.Ordinary } method)
                return [null];

            var callers = method.ContainingType.DeclaringSyntaxReferences
                .Select(reference => reference.SyntaxTree)
                .Distinct()
                .SelectMany(tree => tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Where(call => CalledName(call) == method.Name)
                    .Select(call => (Model: _compilation.GetSemanticModel(tree), Call: call)))
                .Where(caller => SymbolEqualityComparer.Default.Equals(caller.Model.Bound(caller.Call)?.OriginalDefinition, method.OriginalDefinition))
                .ToList();

            return callers.Count == 0
                ? [null]
                : callers.SelectMany(caller => ArgumentFor(caller.Call.ArgumentList, method, parameter) is { } argument
                    ? Read(caller.Model, argument, depth + 1)
                    : [null]);
        }

        private static string? CalledName(InvocationExpressionSyntax call) => call.Expression switch
        {
            SimpleNameSyntax name => name.Identifier.ValueText,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
            _ => null,
        };

        private static ExpressionSyntax? ArgumentFor(ArgumentListSyntax arguments, IMethodSymbol method, IParameterSymbol parameter)
        {
            var index = method.Parameters.IndexOf(parameter);
            return arguments.Arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == parameter.Name)?.Expression
                   ?? (arguments.Arguments.ElementAtOrDefault(index) is { NameColon: null } positional ? positional.Expression : null);
        }

        private static string? WireOf(IFieldSymbol member) =>
            member.GetAttributes()
                .Where(attribute => attribute.AttributeClass?.Name == "EnumMemberAttribute")
                .SelectMany(attribute => attribute.NamedArguments)
                .Where(argument => argument.Key == "Value")
                .Select(argument => argument.Value.Value as string)
                .FirstOrDefault();
    }
}
