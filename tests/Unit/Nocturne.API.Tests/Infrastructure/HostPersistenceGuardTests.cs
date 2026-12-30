using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Nocturne.API.Extensions;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A concept whose persistence module is in Infrastructure.Data is reached from the web host
/// through its contract only. For each concept in <see cref="Concepts"/> this checks three things:
/// no file in the API project contains one of its entity type names, doc comments and comments
/// included, or uses one of its <c>DbSet</c>s of <see cref="NocturneDbContext"/>; no
/// constructor, method, field or property of the API assembly carries one of its entity types;
/// and every listed entity is a type Infrastructure.Data declares. Each slice of #2129 adds its
/// concept as it lands.
/// </summary>
/// <remarks>
/// The file scan does not see an entity reached through a navigation property, so a host member
/// that holds one that way is caught only by the reflection half, and a query that goes through a
/// navigation is not caught at all: a subject read as <c>TenantMember.Subject</c> is a membership
/// read, and a tenant read as <c>MemberInvite.Tenant</c> off a
/// table outside every concept is not seen either. An <see cref="Exemption"/> names a file that may still use the
/// concept's <c>DbSet</c>s or types, with the reason; a later slice or follow-up deletes it. One
/// that <see cref="Exemption.CoversMembers"/> also exempts, for its own concept only, the members
/// of the type the file is named after (or of the one its <c>TypeName</c> names) and of the types
/// nested in it, which is where a local the file holds across an <c>await</c> ends up.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class HostPersistenceGuardTests
{
    private sealed record Exemption(string File, string Reason, bool CoversMembers = false, string? TypeName = null)
    {
        public string TypeName { get; } = TypeName ?? Path.GetFileNameWithoutExtension(File);
    }

    private sealed record Concept(string Name, string[] Entities, string[] DbSets, Exemption[] Exemptions)
    {
        public bool Exempts(string path) => Exemptions.Any(e => e.File == path);

        public bool Exempts(Type type) => Exemptions.Any(e =>
            e.CoversMembers && e.TypeName == Outermost(type).Name);

        private static Type Outermost(Type type) => type.DeclaringType is { } outer ? Outermost(outer) : type;
    }

    private static readonly Concept[] Concepts =
    [
        new("alert rules (#3100)",
            ["AlertRuleEntity", "AlertRuleChannelEntity"],
            ["AlertRules", "AlertRuleChannels"],
            []),
        new("OAuth tokens (#3101)",
            ["OAuthAuthorizationCodeEntity", "OAuthRefreshTokenEntity", "OAuthDeviceCodeEntity"],
            ["OAuthAuthorizationCodes", "OAuthRefreshTokens", "OAuthDeviceCodes"],
            []),
        new("grants and invites (#3102)",
            ["OAuthGrantEntity", "MemberInviteEntity", "RefreshTokenEntity"],
            ["OAuthGrants", "MemberInvites", "RefreshTokens"],
            [
                new("src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs",
                    "dev-only whole-schema snapshot restore that re-points the invites of a tenant alongside every other table in one transaction",
                    CoversMembers: true),
            ]),
        new("OAuth clients (#3102)",
            ["OAuthClientEntity"],
            ["OAuthClients"],
            [
                new("src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs",
                    "dev-only whole-schema snapshot export and restore of a tenant's OAuth clients alongside every other table",
                    CoversMembers: true),
            ]),
        new("subjects and credentials (#3102)",
            ["SubjectEntity", "PasskeyCredentialEntity", "RecoveryCodeEntity", "TotpCredentialEntity",
                "SubjectOidcIdentityEntity", "SubjectAvatarEntity", "SubjectRoleEntity"],
            ["Subjects", "PasskeyCredentials", "RecoveryCodes", "TotpCredentials", "SubjectOidcIdentities",
                "SubjectAvatars", "SubjectRoles"],
            [
                new("src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs",
                    "dev-only whole-schema snapshot export and restore of a tenant's subjects and passkeys alongside every other table",
                    CoversMembers: true),
                new("src/API/Nocturne.API/Services/Alerts/AlertReceiptService.cs",
                    "static helper over the alert read's own context that names the members who saw an alarm from their subject rows"),
            ]),
        new("tenants and memberships (#3102)",
            ["TenantEntity", "TenantMemberEntity", "TenantRoleEntity", "TenantMemberRoleEntity", "TenantMemberReasonEntity",
                "TenantMemberReasonRoleEntity", "MembershipRequestEntity", "OidcProviderEntity", "RoleEntity", "TenantDemoConfigEntity"],
            ["Tenants", "TenantMembers", "TenantRoles", "TenantMemberRoles", "TenantMemberReasons", "TenantMemberReasonRoles",
                "MembershipRequests", "OidcProviders", "Roles", "TenantDemoConfigs"],
            [
                new("src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs",
                    "dev-only whole-schema snapshot export and restore of a tenant, its roles and memberships alongside every other table",
                    CoversMembers: true),
            ]),
        new("connector configuration (#3103)",
            ["ConnectorConfigurationEntity", "ConnectorResetJobEntity"],
            ["ConnectorConfigurations", "ConnectorResetJobs"],
            [
                new("src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs",
                    "dev-only whole-schema snapshot export and restore of a tenant's connector configurations alongside every other table",
                    CoversMembers: true),
            ]),
        new("data sources (#3103)",
            ["DataSourceMetadataEntity"],
            ["DataSourceMetadata"],
            []),
        new("job ledger (#3155)",
            ["JobLedgerEntity"],
            ["JobLedger"],
            []),
        new("health series (#3346)",
            ["BodyWeightEntity", "HeartRateEntity", "StepCountEntity"],
            ["BodyWeights", "HeartRates", "StepCounts"],
            [
                new("src/API/Nocturne.API/Services/Seeding/SampleDataSeeder.cs",
                    "seeds sample body weights straight into the table alongside every other seeded series"),
            ]),
        new("audit logs (#3351)",
            ["MutationAuditLogEntity", "ReadAccessLogEntity"],
            ["MutationAuditLog", "ReadAccessLog"],
            [
                new("src/API/Nocturne.API/Filters/ReadAccessAuditFilter.cs",
                    "host-side writer that builds the read access log row of a request for the queue",
                    CoversMembers: true),
                new("src/API/Nocturne.API/Filters/ReadAccessLogWriter.cs",
                    "host-side writer that queues read access log rows and saves them in batches after the request ends",
                    CoversMembers: true),
                new("src/API/Nocturne.API/Reports/ReportReadAudit.cs",
                    "host-side writer that builds the read access log row of a custom report run for the queue",
                    CoversMembers: true),
            ]),
        new("audit and retention configuration (#3377)",
            ["TenantAuditConfigEntity", "TenantDataRetentionConfigEntity"],
            ["TenantAuditConfig", "TenantDataRetentionConfig"],
            []),
        new("sleep sessions (#3348)",
            ["SleepSessionEntity", "SleepStageEntity", "SleepBiometricSampleEntity"],
            ["SleepSessions", "SleepStages", "SleepBiometricSamples"],
            []),
        new("DND windows and tenant alert settings (#3304)",
            ["DndWindowEntity", "TenantAlertSettingsEntity"],
            ["DndWindows", "TenantAlertSettings"],
            [
                new("src/API/Nocturne.API/Services/Seeding/SampleDataSeeder.cs",
                    "seeds the sample tenant's one cleared window straight into the table alongside every other seeded record"),
            ]),
        new("Google Health grant holders (#3348)",
            ["GoogleHealthGrantHolderEntity"],
            ["GoogleHealthGrantHolders"],
            []),
        new("trackers (#3570)",
            ["TrackerDefinitionEntity", "TrackerInstanceEntity", "TrackerPresetEntity", "TrackerNotificationThresholdEntity"],
            ["TrackerDefinitions", "TrackerInstances", "TrackerPresets", "TrackerNotificationThresholds"],
            []),
        new("in-app notifications (#3680)",
            ["InAppNotificationEntity"],
            ["InAppNotifications"],
            []),
        new("patient record (#3377)",
            ["PatientRecordEntity"],
            ["PatientRecords"],
            [
                new("src/API/Nocturne.API/Services/SetupHub/Items/AboutItem.cs",
                    "asks whether the record holds a clinical field, and joins it with the setup hub row it was confirmed on"),
                new("src/API/Nocturne.API/Services/SetupHub/Items/DevicesItem.cs",
                    "asks whether the owner answered that they take no insulin"),
                new("src/API/Nocturne.API/Services/SetupHub/DeviceSetupService.cs",
                    "asks whether the owner answered that they take no insulin"),
                new("src/API/Nocturne.API/Services/SetupHub/SetupHubService.cs",
                    "reads the record's id with the context that stores it on the setup hub row as confirmed"),
                new("src/API/Nocturne.API/Services/Seeding/SampleDataSeeder.cs",
                    "seeds the sample patient straight into the table alongside every other seeded record"),
            ]),
        new("glucose readings (#3377)",
            ["SensorGlucoseEntity", "MeterGlucoseEntity"],
            ["SensorGlucose", "MeterGlucose"],
            [
                new("src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs",
                    "dev-only count of each tenant's readings and the time of the newest"),
                new("src/API/Nocturne.API/Reports/ReportSignalAvailability.cs",
                    "asks each table a report signal is read from whether it holds a record in a period",
                    CoversMembers: true, TypeName: "ReportDataSources"),
                new("src/API/Nocturne.API/Services/Entries/EntryReadService.cs",
                    "names the table of a withheld reading in the tombstone it reports"),
                new("src/API/Nocturne.API/Services/Realtime/StoredRecordCorrections.cs",
                    "pairs each record type with its table to read the stored rows a correction announces"),
                new("src/API/Nocturne.API/Services/Seeding/SampleDataSeeder.cs",
                    "replays the stored readings so that the seeded alarms match them"),
                new("src/API/Nocturne.API/Services/SetupHub/DeviceSetupService.cs",
                    "reads the device label of the newest reading with the context that reads the devices"),
                new("src/API/Nocturne.API/Services/SetupHub/Items/ConnectDataItem.cs",
                    "asks whether any reading is stored"),
            ]),
        new("boluses and carb intakes (#3377)",
            ["BolusEntity", "CarbIntakeEntity"],
            ["Boluses", "CarbIntakes"],
            [
                new("src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs",
                    "dev-only count of each tenant's records"),
                new("src/API/Nocturne.API/Reports/ReportSignalAvailability.cs",
                    "asks each table a report signal is read from whether it holds a record in a period"),
                new("src/API/Nocturne.API/Services/BackgroundServices/AapsIcfgInsulinRepairJob.cs",
                    "one-time repair of the insulin link and curve of stored boluses, in a batch per tenant"),
                new("src/API/Nocturne.API/Services/Realtime/StoredRecordCorrections.cs",
                    "pairs each record type with its table to read the stored rows a correction announces"),
                new("src/API/Nocturne.API/Services/Seeding/SampleDataSeeder.cs",
                    "reads the seeded carb intakes to attach their foods"),
                new("src/API/Nocturne.API/Services/SetupHub/TherapySettingGapReader.cs",
                    "asks whether recent insulin and carbs are stored"),
                new("src/API/Nocturne.API/Services/Treatments/LegacyTreatmentTables.cs",
                    "queries of the served treatments over the eight record tables, not yet behind a contract"),
                new("src/API/Nocturne.API/Services/V4/SplitMeals.cs",
                    "reads the carbs of a meal that Nightscout split, on the context the treatment decomposer opened"),
                new("src/API/Nocturne.API/Services/V4/TreatmentDecomposer.cs",
                    "delete and key paths over the eight record tables, not yet behind a contract",
                    CoversMembers: true),
            ]),
    ];

    private const string Host = "src/API/Nocturne.API";

    private static readonly Assembly Api = typeof(ServiceRegistrationExtensions).Assembly;
    private static readonly Assembly Data = typeof(NocturneDbContext).Assembly;

    [Fact]
    public void NoHostFileNamesAnEntityOrDbSetOfAConcept()
    {
        var uses = MemberUses.Of(RepoSources.Under(Host).AsParallel().AsOrdered()
            .SelectMany(file => Concepts
                .Where(concept => !concept.Exempts(file.Path))
                .Select(concept => UsesOf(concept, RepoCompilation.Api, file))));

        uses.Unbound.Should().BeEmpty("a use the scan cannot bind proves nothing");
        uses.Members.Should().BeEmpty("the host reaches a ported concept's rows through its repository contract, not its entities or DbSets");
    }

    [Fact]
    public void NoHostMemberCarriesAnEntityOfAConcept()
    {
        var entities = Concepts.SelectMany(c => c.Entities.Select(entity => (entity, concept: c)))
            .ToDictionary(pair => pair.entity, pair => pair.concept, StringComparer.Ordinal);
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        var members = Api.GetTypes()
            .Where(t => !t.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            .SelectMany(t => t.GetConstructors(all).SelectMany(c => c.GetParameters().Select(p => p.ParameterType))
                .Concat(t.GetMethods(all).SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType)))
                .Concat(t.GetFields(all).Select(f => f.FieldType))
                .Concat(t.GetProperties(all).Select(p => p.PropertyType))
                .SelectMany(EntitiesIn)
                .Where(entity => entities.TryGetValue(entity, out var concept) && !concept.Exempts(t))
                .Select(entity => $"{t.FullName}({entity})"))
            .Distinct()
            .ToList();

        members.Should().BeEmpty("a host member that carries an entity is persistence code outside its module");
    }

    [Fact]
    public void EveryListedEntityIsDeclaredInInfrastructureData()
    {
        var declared = Data.GetTypes().Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var dbSets = typeof(NocturneDbContext).GetProperties().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        Concepts.SelectMany(c => c.Entities).Should().OnlyContain(entity => declared.Contains(entity), "a renamed entity would drop out of the guard");
        Concepts.SelectMany(c => c.DbSets).Should().OnlyContain(set => dbSets.Contains(set), "a renamed DbSet would drop out of the guard");
    }

    [Fact]
    public void EveryExemptFileExistsAndUsesItsConcept()
    {
        var files = RepoSources.Under(Host).ToDictionary(file => file.Path, StringComparer.Ordinal);
        var exemptions = Concepts.SelectMany(c => c.Exemptions.Select(e => (Concept: c, Exemption: e))).ToList();

        exemptions.Should().NotBeEmpty();
        foreach (var (concept, exemption) in exemptions)
        {
            files.Should().ContainKey(exemption.File);
            UsesOf(concept, RepoCompilation.Api, files[exemption.File]).Members
                .Should().NotBeEmpty($"{exemption.File} is exempt from {concept.Name} but uses none of it");
        }
    }

    /// <summary>
    /// A member exemption is the listing concept's alone: the same file's types stay checked for
    /// every other concept, and a file exempt from the text scan only is not exempt here at all.
    /// </summary>
    [Fact]
    public void AMemberExemptionBelongsToTheConceptThatListsIt()
    {
        var devAdmin = Api.GetType("Nocturne.API.Controllers.V4.DevOnly.DevAdminController")!;
        var receipts = Api.GetType("Nocturne.API.Services.Alerts.AlertReceiptService")!;
        var grants = Concepts.Single(c => c.Name.StartsWith("grants", StringComparison.Ordinal));
        var tokens = Concepts.Single(c => c.Name.StartsWith("OAuth tokens", StringComparison.Ordinal));
        var subjects = Concepts.Single(c => c.Name.StartsWith("subjects", StringComparison.Ordinal));

        grants.Exempts(devAdmin).Should().BeTrue();
        grants.Exempts(devAdmin.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public).FirstOrDefault() ?? devAdmin).Should().BeTrue();
        tokens.Exempts(devAdmin).Should().BeFalse("the file is listed by another concept");
        Concepts[0].Exempts(devAdmin).Should().BeFalse();
        subjects.Exempts("src/API/Nocturne.API/Services/Alerts/AlertReceiptService.cs").Should().BeTrue();
        subjects.Exempts(receipts).Should().BeFalse("a text-scan exemption does not cover members");
    }

    [Theory]
    [InlineData("class C { object M() => new AlertRuleEntity(); }", true)]
    [InlineData("/// <see cref=\"AlertRuleEntity.AllowThroughDnd\"/>\nclass C { }", true)]
    [InlineData("class C { object M() => new AlertRuleEntityBuilder(); } class AlertRuleEntityBuilder { }", false)]
    [InlineData("class C { object M(NocturneDbContext db) => db.AlertRules.Count(); }", true)]
    [InlineData("class C { object? M(NocturneDbContext? db) => db?.AlertRules; }", true)]
    [InlineData("class C { object M(Lease lease) => lease.Context.AlertRules; }", true)]
    [InlineData("class C { object M(Page page) => page.AlertRules; } class Page { public int AlertRules; }", false)]
    [InlineData("class C { void M() { } } // AlertRules", false)]
    public void FindsAnEntityNameAndADbSetOfTheContextOnly(string source, bool expected)
    {
        var file = new SourceFile("f.cs", source);
        var uses = UsesOf(Concepts[0], RepoCompilation.BesideTheApi(file, Support), file);

        uses.Unbound.Should().BeEmpty();
        uses.Members.Any().Should().Be(expected);
    }

    [Fact]
    public void ReportsADbSetNameItCannotBind()
    {
        var file = new SourceFile("f.cs", "class C { object M() => Missing.AlertRules; }");

        UsesOf(Concepts[0], RepoCompilation.BesideTheApi(file, Support), file).Unbound.Should().NotBeEmpty();
    }

    private const string Support = """
        global using Nocturne.Infrastructure.Data;
        global using Nocturne.Infrastructure.Data.Entities;
        class Lease { public NocturneDbContext Context = null!; }
        """;

    /// <summary>Where <paramref name="file"/> spells an entity of <paramref name="concept"/> or uses one of its <c>DbSet</c>s.</summary>
    private static MemberUses UsesOf(Concept concept, CSharpCompilation compilation, SourceFile file)
    {
        var sets = compilation.MembersUsing(file, concept.DbSets, symbol => symbol.IsMember(typeof(NocturneDbContext), symbol.Name));
        return sets with
        {
            Members = [.. sets.Members, .. concept.Entities.Where(entity => NamePattern(entity).IsMatch(file.Text)).Select(entity => $"{file.Path}({entity})")],
        };
    }

    private static Regex NamePattern(string entity) => new($@"\b{Regex.Escape(entity)}\b", RegexOptions.CultureInvariant);

    /// <summary>The entity names a type names, directly or as a generic or element type.</summary>
    private static IEnumerable<string> EntitiesIn(Type type)
    {
        if (type.HasElementType)
            return EntitiesIn(type.GetElementType()!);

        if (type.IsGenericType)
            return type.GetGenericArguments().SelectMany(EntitiesIn);

        return type.Assembly == Data ? [type.Name] : [];
    }
}
