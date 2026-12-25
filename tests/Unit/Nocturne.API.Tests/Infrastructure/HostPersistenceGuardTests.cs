using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Nocturne.API.Extensions;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A concept whose persistence module is in Infrastructure.Data is reached from the web host
/// through its contract only. For each concept in <see cref="Concepts"/> this checks three things:
/// no file in the API project contains one of its entity type names or one of its
/// <c>DbSet</c>s as a member access (<c>.AlertRules</c>), doc comments and comments included; no
/// constructor, method, field or property of the API assembly carries one of its entity types;
/// and every listed entity is a type Infrastructure.Data declares. Each slice of #2129 adds its
/// concept as it lands.
/// </summary>
/// <remarks>
/// The text scan does not see an entity reached through a navigation property, so a host member
/// that holds one that way is caught only by the reflection half, and a query that goes through a
/// navigation is not caught at all: a subject read as <c>TenantMember.Subject</c> is a membership
/// read, and a tenant read as <c>MemberInvite.Tenant</c> off a
/// table outside every concept is not seen either. An <see cref="Exemption"/> names a file that may still use the
/// concept's <c>DbSet</c>s or types, with the reason; a later slice or follow-up deletes it. One
/// that <see cref="Exemption.CoversMembers"/> also exempts, for its own concept only, the members
/// of the type the file is named after and of the types nested in it, which is where a local the
/// file holds across an <c>await</c> ends up.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class HostPersistenceGuardTests
{
    private sealed record Exemption(string File, string Reason, bool CoversMembers = false);

    private sealed record Concept(string Name, string[] Entities, string[] DbSets, Exemption[] Exemptions)
    {
        public IEnumerable<Regex> Patterns =>
            Entities.Select(NamePattern).Concat(DbSets.Select(DbSetPattern));

        public bool Exempts(string path) => Exemptions.Any(e => e.File == path);

        public bool Exempts(Type type) => Exemptions.Any(e =>
            e.CoversMembers && Path.GetFileNameWithoutExtension(e.File) == Outermost(type).Name);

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
                new("src/API/Nocturne.API/Validators/Admin/DevSnapshotDtoValidator.cs",
                    "validates the snapshot body's OAuthClients list, which shares the DbSet's name"),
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
                new("src/API/Nocturne.API/Validators/Admin/DevSnapshotDtoValidator.cs",
                    "validates the snapshot body's Subjects and PasskeyCredentials lists, which share the DbSets' names"),
                new("src/API/Nocturne.API/Services/Alerts/AlertReceiptService.cs",
                    "static helper over the alert read's own context that names the members who saw an alarm from their subject rows"),
            ]),
        new("tenants and memberships (#3102)",
            ["TenantEntity", "TenantMemberEntity", "TenantRoleEntity", "TenantMemberRoleEntity", "TenantMemberReasonEntity",
                "TenantMemberReasonRoleEntity", "MembershipRequestEntity", "OidcProviderEntity", "RoleEntity", "TenantDemoConfigEntity"],
            // Roles is not listed: ".Roles" is also a member of AuthContext, the Nightscout Subject, the
            // token claims and TenantMemberDto, so the global role catalogue is guarded by its entity type
            // alone, and a bare "db.Roles" query that names no RoleEntity is the one shape the scan misses.
            ["Tenants", "TenantMembers", "TenantRoles", "TenantMemberRoles", "TenantMemberReasons", "TenantMemberReasonRoles",
                "MembershipRequests", "OidcProviders", "TenantDemoConfigs"],
            [
                new("src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs",
                    "dev-only whole-schema snapshot export and restore of a tenant, its roles and memberships alongside every other table",
                    CoversMembers: true),
                new("src/API/Nocturne.API/Validators/Admin/DevSnapshotDtoValidator.cs",
                    "validates the snapshot body's Tenants list, which shares the DbSet's name"),
            ]),
        new("connector configuration (#3103)",
            ["ConnectorConfigurationEntity", "ConnectorResetJobEntity"],
            ["ConnectorConfigurations", "ConnectorResetJobs"],
            [
                new("src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs",
                    "dev-only whole-schema snapshot export and restore of a tenant's connector configurations alongside every other table",
                    CoversMembers: true),
                new("src/API/Nocturne.API/Validators/Admin/DevSnapshotDtoValidator.cs",
                    "validates the snapshot body's ConnectorConfigurations list, which shares the DbSet's name"),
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
                new("src/API/Nocturne.API/Authorization/ActogramReadScopeGuard.cs",
                    "clears the actogram response's HeartRates and StepCounts, which share the DbSets' names"),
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
            [
                new("src/API/Nocturne.API/Services/ChartData/Stages/DtoMappingStage.cs",
                    "reads the chart context's SleepSessions, which shares the DbSet's name"),
                new("src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs",
                    "reports the seeder's SleepSessions count, which shares the DbSet's name"),
            ]),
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
                    "asks in one query whether the record holds a clinical field, or is the one the setup hub row was confirmed for"),
                new("src/API/Nocturne.API/Services/SetupHub/Items/DevicesItem.cs",
                    "asks whether the owner answered that they take no insulin"),
                new("src/API/Nocturne.API/Services/SetupHub/DeviceSetupService.cs",
                    "asks whether the owner answered that they take no insulin"),
                new("src/API/Nocturne.API/Services/SetupHub/SetupHubService.cs",
                    "reads the record's id with the context that stores it on the setup hub row as confirmed"),
                new("src/API/Nocturne.API/Services/Seeding/SampleDataSeeder.cs",
                    "seeds the sample patient straight into the table alongside every other seeded record"),
            ]),
    ];

    private const string Host = "src/API/Nocturne.API";

    private static readonly Assembly Api = typeof(ServiceRegistrationExtensions).Assembly;
    private static readonly Assembly Data = typeof(NocturneDbContext).Assembly;

    [Fact]
    public void NoHostFileNamesAnEntityOrDbSetOfAConcept()
    {
        var namers = RepoSources.Under(Host)
            .SelectMany(file => Concepts
                .Where(concept => !concept.Exempts(file.Path))
                .SelectMany(concept => concept.Patterns)
                .Where(pattern => pattern.IsMatch(file.Text))
                .Select(pattern => $"{file.Path}({pattern})"))
            .ToList();

        namers.Should().BeEmpty("the host reaches a ported concept's rows through its repository contract, not its entities or DbSets");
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
        var root = RepoTree.Root;
        var exemptions = Concepts.SelectMany(c => c.Exemptions.Select(e => (Concept: c, Exemption: e))).ToList();

        exemptions.Should().NotBeEmpty();
        foreach (var (concept, exemption) in exemptions)
        {
            var text = File.ReadAllText(Path.Combine(root, exemption.File));
            concept.Patterns.Should().Contain(pattern => pattern.IsMatch(text), $"{exemption.File} is exempt from {concept.Name} but uses none of it");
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
    [InlineData("var rule = new AlertRuleEntity();", true)]
    [InlineData("/// <see cref=\"AlertRuleEntity.AllowThroughDnd\"/>", true)]
    [InlineData("var rule = new AlertRuleEntityBuilder();", false)]
    [InlineData("await db.AlertRules.Where(r => r.Id == id).ExecuteDeleteAsync(ct);", true)]
    [InlineData("var rules = alerts.AlertRulesController;", false)]
    [InlineData("var rules = await _alerts.GetRulesAsync(tenant, ct); // AlertRules", false)]
    public void FindsAWholeNameOrAMemberAccessOnly(string text, bool expected) =>
        Concepts[0].Patterns.Any(pattern => pattern.IsMatch(text)).Should().Be(expected);

    private static Regex NamePattern(string entity) => new($@"\b{Regex.Escape(entity)}\b", RegexOptions.CultureInvariant);

    private static Regex DbSetPattern(string dbSet) => new($@"\.{Regex.Escape(dbSet)}\b", RegexOptions.CultureInvariant);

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
