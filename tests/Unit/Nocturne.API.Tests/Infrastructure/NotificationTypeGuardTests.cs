using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Services.NotificationTemplates;
using Nocturne.API.Services.Notifications;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Deleting an account removes the notices <see cref="NotificationSubjectNaming"/> declares as naming
/// the person. A notice type without a template, or a template that does not say whether it names a
/// person, would leave a name in someone else's inbox with nothing to catch it. Every
/// <see cref="InAppNotificationType"/> has a template, and every template's
/// <see cref="NotificationTemplate.NamesSubject"/> agrees with the catalogue. Every registered type has a
/// producer: its wire string as a string literal, or its enum member, in code under <c>src</c> other than
/// the enum, the registry and the catalogue; a comment never counts.
/// </summary>
/// <remarks>
/// The creation APIs take the enum, so the compiler holds every created type to a member. The scan
/// reads the bound sources for what it cannot see: a member nothing raises. A producer is a string
/// literal or a name the model binds to a member of the notice enum.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class NotificationTypeGuardTests
{
    private const string NoticeEnum = "Nocturne.Core.Models.InAppNotificationType";

    private static readonly Lazy<NoticeScan> SrcScan = new(
        () => new NoticeScan(RepoCompilation.Under("src"), [.. RepoSources.Src.Select(file => file.Tree)], NoticeEnum));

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
        "api-key-stored-in-records",
        "api-key-refused",
        "connector.declaredZoneChanged",
        "connector.deviceClockDeviation",
        "connector.fingerSticksOnly",
        "connector.insulin_unread",
        "connector.sign_in_needed",
        "connector.sourceEnding",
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
        "system.database_disk_low",
        "system.help_response",
        "system.instance_key_changed",
        "system.instance_key_changed_platform",
        "system.key_ring_unencrypted",
        "system.release_installed",
        "system.relay_discord_not_linked",
        "system.relay_ending",
        "system.relay_outage",
        "system.fallback_failed",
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
    public void EveryProducerBinds()
    {
        SrcScan.Value.Unbound.Should().BeEmpty("a name the scan cannot bind may be a notice's");
    }

    [Fact]
    public void EveryNoticeTypeHasATemplate()
    {
        Enum.GetValues<InAppNotificationType>().Except(Templates.Select(t => t.Type)).Should().BeEmpty(
            "register the type in BuiltInNotificationTemplates and say whether it names a person");
    }

    [Fact]
    public void EveryTemplateNamingAPersonIsDeclaredAndEveryDeclaredTypeHasOne()
    {
        Templates.Where(t => t.NamesSubject).Select(t => t.Type.ToWireString()).Should().BeEquivalentTo(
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
            (RegistryFile, "class R { T Type = T.Dead; string Other = \"wire.type\"; }"),
            (FilePath, "class A { object M() { var t = \"wire.type\"; return T.Member; } }"));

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
            (FilePath, "class A { object M() => T.XPlatform; }"));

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
        var template = new NotificationTemplate { Type = InAppNotificationType.TeamRenamed, Category = NotificationCategory.Informational, NamesSubject = false };
        registry.Register(template);

        var again = () => registry.Register(
            new NotificationTemplate { Type = InAppNotificationType.TeamRenamed, Category = NotificationCategory.Informational, NamesSubject = true });

        again.Should().Throw<InvalidOperationException>();
        registry.GetTemplate(InAppNotificationType.TeamRenamed).Should().BeSameAs(template);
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

    private static string[] RegisteredTypes() => [.. Templates.Select(t => t.Type.ToWireString())];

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

    private const string Support = "global using System.Runtime.Serialization;";

    private static NoticeScan ScanOf(params (string Path, string Source)[] files) => ScanOf("T", files);

    /// <summary>A scan of inline files, each at its path, with <paramref name="noticeEnum"/> as the notice enum.</summary>
    private static NoticeScan ScanOf(string noticeEnum, params (string Path, string Source)[] files)
    {
        var compilation = RepoCompilation.OfSnippets([("src/Support.cs", Support), .. files]);
        return new NoticeScan(compilation, [.. compilation.SyntaxTrees.TakeLast(files.Length)], noticeEnum);
    }

    private sealed class NoticeScan
    {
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
                if (excluded.Contains(tree.FilePath))
                    continue;
                var text = tree.GetText().ToString();
                ReadProducers(tree, notices, memberNames.Any(name => text.Contains(name, StringComparison.Ordinal)) ? memberNames : []);
            }
        }

        public List<string> Unbound { get; } = [];

        public HashSet<string> Literals { get; } = new(StringComparer.Ordinal);

        public HashSet<string> ProducedMembers { get; } = new(StringComparer.Ordinal);

        /// <summary>The member of the notice enum each wire string names.</summary>
        public Dictionary<string, string> WireNames() =>
            (_compilation.GetTypeByMetadataName(_noticeEnum)?.GetMembers().OfType<IFieldSymbol>() ?? [])
                .Where(field => WireOf(field) is not null)
                .ToDictionary(field => WireOf(field)!, field => field.Name);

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

        private static string? WireOf(IFieldSymbol member) =>
            member.GetAttributes()
                .Where(attribute => attribute.AttributeClass?.Name == "EnumMemberAttribute")
                .SelectMany(attribute => attribute.NamedArguments)
                .Where(argument => argument.Key == "Value")
                .Select(argument => argument.Value.Value as string)
                .FirstOrDefault();
    }
}
