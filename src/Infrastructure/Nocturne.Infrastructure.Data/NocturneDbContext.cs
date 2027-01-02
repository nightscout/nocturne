using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.ValueGenerators;
using Nocturne.Infrastructure.Data.Logging;

namespace Nocturne.Infrastructure.Data;

/// <summary>
/// Entity Framework DbContext for PostgreSQL database operations
/// Multitenant architecture with per-tenant global query filters
/// </summary>
public class NocturneDbContext : DbContext, IDataProtectionKeyContext
{
    private readonly DbContextOptions<NocturneDbContext> _options;

    /// <summary>
    /// Key of the global query filter restricting every <see cref="ITenantScoped"/> entity to
    /// <see cref="TenantId"/>.
    /// </summary>
    public const string TenantFilterKey = "tenant_isolation";

    /// <summary>
    /// Key of the global query filter hiding soft-deleted rows of every <see cref="ISoftDeletable"/>
    /// entity. Named separately from <see cref="TenantFilterKey"/> so a purge can lift it alone —
    /// see <see cref="Extensions.PurgeExtensions"/>.
    /// </summary>
    public const string SoftDeleteFilterKey = "soft_delete";

    /// <summary>
    /// Key of the global query filter hiding the rows marked <see cref="DeviceEventEntity.InferenceHidden"/>:
    /// the sensor starts the sensor session inference wrote, while the tenant has turned sensor change
    /// detection off. The rows stay stored, so turning it on again shows them; a read that has to see
    /// them lifts only this key. The mark is a column of the row, not a read of the setting, because a
    /// public share cannot read the setting.
    /// </summary>
    public const string InferredSensorSessionFilterKey = "inferred_sensor_sessions";

    /// <summary>
    /// Name of the shadow property flagging a user-initiated soft delete.
    /// </summary>
    public const string DeletedByUserProperty = "DeletedByUser";

    /// <summary>The mark of a treatment row v3 clients are not told of (<see cref="LoopRecords"/>).</summary>
    public const string LoopWithholdingProperty = "LoopWithholding";

    /// <summary>
    /// Name of the shadow property holding the <see cref="ISoftDeletable.DeletedAt"/> of a delete that a person
    /// asked for and that blocks no re-import, on the entities <see cref="PatientRecordRetention"/> covers.
    /// </summary>
    public const string ReleasedDeleteAtProperty = "ReleasedDeleteAt";

    /// <summary>
    /// The most rows of one entity type a single save will stamp with the same
    /// <see cref="ISystemTimestamped.SysUpdatedAt"/> millisecond. A bulk import of one type wider
    /// than this spreads onto successive milliseconds, so one tie group can never drag a
    /// <see cref="HistoryPage"/> page past roughly twice its limit.
    /// </summary>
    public const int SystemTimestampGroupSize = 1000;

    /// <summary>
    /// The stamp of the row at <paramref name="index"/> in a write stamped from <paramref name="at"/>:
    /// <see cref="SystemTimestampGroupSize"/> rows to a millisecond.
    /// </summary>
    internal static DateTime StampAt(DateTime at, int index) => at.AddMilliseconds(index / SystemTimestampGroupSize);

    /// <summary>
    /// <paramref name="items"/> in groups of <see cref="SystemTimestampGroupSize"/>, each with the stamp
    /// (<see cref="StampAt"/>) its rows take, for a write that stamps a group by one statement. The
    /// first group is group <paramref name="firstGroup"/> of the write, for a write that stamps in several parts.
    /// </summary>
    internal static IEnumerable<(T[] Items, DateTime Stamp)> StampGroups<T>(
        IEnumerable<T> items, DateTime at, int firstGroup = 0) =>
        items.Chunk(SystemTimestampGroupSize)
            .Select((group, i) => (group, StampAt(at, (firstGroup + i) * SystemTimestampGroupSize)));

    /// <summary>
    /// The context's clock, <see cref="TimeProvider.System"/> unless <see cref="INocturneDbContextFactory"/>
    /// set the scope's, so a stamp and a service that compares it read one clock.
    /// </summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// The context clock's UTC time truncated to the microsecond a PostgreSQL <c>timestamptz</c>
    /// stores, so that a stamp held in memory equals the one read back from its row.
    /// </summary>
    public DateTime NowAtStoredPrecision() => AtStoredPrecision(Clock.GetUtcNow().UtcDateTime);

    /// <summary><paramref name="value"/> truncated to the microsecond a PostgreSQL <c>timestamptz</c> stores.</summary>
    public static DateTime AtStoredPrecision(DateTime value) =>
        value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMicrosecond));

    /// <summary>
    /// Initializes a new instance of the NocturneDbContext class
    /// </summary>
    /// <param name="options">The options for this context</param>
    public NocturneDbContext(DbContextOptions<NocturneDbContext> options)
        : base(WithShareFields(options))
    {
        _options = options;
    }

    /// <summary>
    /// The application service provider these options were built with, or null when the context was
    /// constructed from a bare <see cref="DbContextOptionsBuilder{TContext}"/> (design-time, tests).
    /// Read during <see cref="OnModelCreating"/> to resolve services the model itself depends on.
    /// </summary>
    private IServiceProvider? ApplicationServices =>
        _options.FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>()
            ?.ApplicationServiceProvider;

    /// <remarks>
    /// Not in <c>OnConfiguring</c>: EF Core builds a service provider for the options of the constructor too, which no
    /// context would then use.
    /// </remarks>
    private static DbContextOptions<NocturneDbContext> WithShareFields(DbContextOptions<NocturneDbContext> options) =>
        new DbContextOptionsBuilder<NocturneDbContext>(options)
            .ReplaceService<IStructuralTypeMaterializerSource, ShareFieldMaterializerSource>()
            .Options;

    /// <summary>Whether a connection of this context was opened while its reader was no share.</summary>
    internal bool OpenedAsNoShare { get; set; }

    private Guid? _tenantPin;

    /// <summary>
    /// The scope this context reads its tenant, share, clamp and audit state from. Left unset, the
    /// context reads <see cref="TenantReadContext.FailClosed"/>.
    /// </summary>
    internal TenantReadContext ReadContext { get; set; } = TenantReadContext.FailClosed;

    /// <summary>
    /// The tenant whose rows this context reaches: a pin when one is set, otherwise the scope's
    /// resolved tenant, read live. The tenant query filter and the <c>app.current_tenant_id</c> GUC
    /// both read it. Only <see cref="INocturneDbContextFactory"/>,
    /// <see cref="Extensions.RlsPinningExtensions.PinTenantAsync"/> and
    /// <see cref="Extensions.RlsPinningExtensions.InTenantForTransactionAsync{T}"/> pin it; the last
    /// leaves the context pinned to the tenant it read before the call.
    /// </summary>
    public Guid TenantId
    {
        get => _tenantPin ?? ReadContext.TenantId;
        internal set => _tenantPin = value;
    }

    /// <summary>
    /// <see cref="TenantId"/> as an optional, for the non-tenant-scoped columns that record which
    /// tenant an action targeted and must stay null rather than empty on an unpinned context.
    /// </summary>
    public Guid? TenantIdOrNull => TenantId == Guid.Empty ? null : TenantId;

    /// <summary>
    /// The subject whose own rows a subject-scoped cross-tenant read may reach, carried to the
    /// <c>app.current_subject_id</c> GUC. <see cref="Guid.Empty"/> writes it empty, which the
    /// <c>subject_pin</c> policy reads as unset, admitting every row.
    /// </summary>
    public Guid SubjectId { get; internal set; }

    /// <summary>False for a context running on a <see cref="Services.ScopeConnection"/> another context opened.</summary>
    internal bool OwnsConnection { get; set; } = true;

    /// <summary>
    /// The audit actor <see cref="Interceptors.MutationAuditInterceptor"/> attributes this context's
    /// writes to: the scope's <see cref="IAuditContext"/>, or none for a context with no scope.
    /// </summary>
    public IAuditContext? AuditContext => ReadContext.AuditContext;

    /// <summary>The scope's <see cref="TenantReadContext.IsShare"/>, carried to <c>app.is_share</c>.</summary>
    public bool IsShareContext => ReadContext.IsShare;

    /// <summary>
    /// The scope's <see cref="TenantReadContext.VisibleCategories"/>, carried to
    /// <c>app.visible_categories</c>.
    /// </summary>
    public string? VisibleCategories => ReadContext.VisibleCategories;

    /// <summary>
    /// The scope's <see cref="TenantReadContext.ShareFullHistory"/>, carried to
    /// <c>app.share_full_history</c>.
    /// </summary>
    public bool ShareFullHistory => ReadContext.ShareFullHistory;

    /// <summary>
    /// The scope's <see cref="TenantReadContext.HistoryClamped"/>, carried to <c>app.history_clamped</c>.
    /// </summary>
    public bool HistoryClamped => ReadContext.HistoryClamped;

    public DbSet<FoodEntity> Foods { get; set; }

    public DbSet<ConnectorFoodEntryEntity> ConnectorFoodEntries { get; set; }

    public DbSet<TreatmentFoodEntity> TreatmentFoods { get; set; }

    public DbSet<UserFoodFavoriteEntity> UserFoodFavorites { get; set; }

    /// <summary>The Nightscout v3 settings collection.</summary>
    public DbSet<SettingsEntity> Settings { get; set; }

    public DbSet<UISettingsEntity> UISettings { get; set; }

    public DbSet<MyFitnessPalMatchingSettingsEntity> MyFitnessPalMatchingSettings { get; set; }

    public DbSet<ExerciseAdjustmentSettingsEntity> ExerciseAdjustmentSettings { get; set; }

    public DbSet<SiteRotationSettingsEntity> SiteRotationSettings { get; set; }

    public DbSet<GlucoseProcessingSettingsEntity> GlucoseProcessingSettings { get; set; }

    public DbSet<SampleDataTimelineEntity> SampleDataTimelines { get; set; }

    public DbSet<StepCountEntity> StepCounts { get; set; }

    public DbSet<FluidIntakeEntity> FluidIntakes { get; set; }

    public DbSet<HeartRateEntity> HeartRates { get; set; }

    public DbSet<BodyWeightEntity> BodyWeights { get; set; }

    // Authentication and Authorization entities

    public DbSet<RefreshTokenEntity> RefreshTokens { get; set; }

    public DbSet<SubjectEntity> Subjects { get; set; }

    public DbSet<SubjectAvatarEntity> SubjectAvatars { get; set; }

    public DbSet<RoleEntity> Roles { get; set; }

    public DbSet<SubjectRoleEntity> SubjectRoles { get; set; }

    public DbSet<OidcProviderEntity> OidcProviders { get; set; }

    public DbSet<AuthAuditLogEntity> AuthAuditLog { get; set; }

    public DbSet<MutationAuditLogEntity> MutationAuditLog { get; set; }

    public DbSet<PasskeyCredentialEntity> PasskeyCredentials { get; set; }

    public DbSet<RecoveryCodeEntity> RecoveryCodes { get; set; }

    public DbSet<TotpCredentialEntity> TotpCredentials { get; set; }

    public DbSet<TotpStepUpTokenEntity> TotpStepUpTokens { get; set; }

    public DbSet<PendingIdentityLinkEntity> PendingIdentityLinks { get; set; }

    public DbSet<SpentPasskeyChallengeEntity> SpentPasskeyChallenges { get; set; }

    public DbSet<TrustedDeviceEntity> TrustedDevices { get; set; }

    /// <summary>
    /// ASP.NET Core Data Protection key ring — persisted so keys survive container restarts.
    /// Not tenant-scoped; no RLS.
    /// </summary>
    public DbSet<DataProtectionKey> DataProtectionKeys { get; set; }

    public DbSet<DataSourceMetadataEntity> DataSourceMetadata { get; set; }

    // Tracker entities

    public DbSet<TrackerDefinitionEntity> TrackerDefinitions { get; set; }

    public DbSet<TrackerInstanceEntity> TrackerInstances { get; set; }

    public DbSet<TrackerPresetEntity> TrackerPresets { get; set; }

    public DbSet<TrackerNotificationThresholdEntity> TrackerNotificationThresholds { get; set; }

    // StateSpan entities

    public DbSet<StateSpanEntity> StateSpans { get; set; }

    public DbSet<SystemEventEntity> SystemEvents { get; set; }

    // Sleep entities

    public DbSet<SleepSessionEntity> SleepSessions { get; set; }

    public DbSet<SleepStageEntity> SleepStages { get; set; }

    public DbSet<SleepBiometricSampleEntity> SleepBiometricSamples { get; set; }

    // Migration tracking entities

    public DbSet<MigrationSourceEntity> MigrationSources { get; set; }

    public DbSet<MigrationRunEntity> MigrationRuns { get; set; }

    public DbSet<ConnectorResetJobEntity> ConnectorResetJobs { get; set; }

    public DbSet<JobLedgerEntity> JobLedger { get; set; }

    public DbSet<LinkedRecordEntity> LinkedRecords { get; set; }

    /// <summary>The data-free blocks erased records leave against their re-creation.</summary>
    public DbSet<RecreationBlockEntity> RecreationBlocks { get; set; }

    public DbSet<DedupReconcileStateEntity> DedupReconcileState { get; set; }

    // Connector Configuration entities

    public DbSet<ConnectorConfigurationEntity> ConnectorConfigurations { get; set; }

    /// <summary>
    /// Instance-wide platform configuration (not tenant-scoped): encrypted bot-platform credentials
    /// (Discord, Slack, Telegram, WhatsApp) and platform-level config.
    /// </summary>
    public DbSet<PlatformSettingsEntity> PlatformSettings { get; set; }

    /// <summary>
    /// One-time notices sent to tenant owners (not tenant-scoped), one per kind, version and owner.
    /// </summary>
    public DbSet<OwnerNoticeEntity> OwnerNotices { get; set; }

    public DbSet<InstanceKeyCheckEntity> InstanceKeyChecks { get; set; }

    public DbSet<PageViewCountEntity> PageViewCounts { get; set; }

    public DbSet<UsageReportStateEntity> UsageReportStates { get; set; }

    /// <summary>
    /// Notices senders outside Nocturne sent to members (not tenant-scoped), one per sender, tenant,
    /// member and key.
    /// </summary>
    public DbSet<ExternalNotificationEntity> ExternalNotifications { get; set; }

    // In-App Notification entities

    public DbSet<InAppNotificationEntity> InAppNotifications { get; set; }

    public DbSet<NotificationBellMuteEntity> NotificationBellMutes { get; set; }

    public DbSet<ClockFaceEntity> ClockFaces { get; set; }

    // OAuth 2.0 entities

    public DbSet<OAuthClientEntity> OAuthClients { get; set; }

    public DbSet<OAuthGrantEntity> OAuthGrants { get; set; }

    public DbSet<OAuthRefreshTokenEntity> OAuthRefreshTokens { get; set; }

    public DbSet<OAuthDeviceCodeEntity> OAuthDeviceCodes { get; set; }

    public DbSet<OAuthAuthorizationCodeEntity> OAuthAuthorizationCodes { get; set; }

    public DbSet<LoginCodeEntity> LoginCodes { get; set; } = null!;

    public DbSet<MemberInviteEntity> MemberInvites { get; set; } = null!;

    public DbSet<TenantCreationInviteEntity> TenantCreationInvites { get; set; } = null!;

    public DbSet<TenantCreationInviteUseEntity> TenantCreationInviteUses { get; set; } = null!;

    public DbSet<PlatformPolicyEntity> PlatformPolicy { get; set; } = null!;

    /// <summary>The keys this server signs with when it speaks to another server (not tenant-scoped).</summary>
    public DbSet<PeerSigningKeyEntity> PeerSigningKeys { get; set; } = null!;

    /// <summary>The other Nocturne servers this one has linked with (not tenant-scoped).</summary>
    public DbSet<PeerEntity> Peers { get; set; } = null!;

    /// <summary>This instance's registration with Nocturne Relay, one row at most (not tenant-scoped).</summary>
    public DbSet<RelayRegistrationEntity> RelayRegistrations { get; set; } = null!;

    /// <summary>Relay-signed proofs naming Discord users, held until their link reaches the relay.</summary>
    public DbSet<RelayLinkProofEntity> RelayLinkProofs { get; set; } = null!;

    public DbSet<PeerKeyEntity> PeerKeys { get; set; } = null!;

    /// <summary>The operator's listed and blocked server addresses (not tenant-scoped).</summary>
    public DbSet<PeerAddressRuleEntity> PeerAddressRules { get; set; } = null!;

    /// <summary>The signing keys the operator blocked (not tenant-scoped).</summary>
    public DbSet<PeerKeyBlockEntity> PeerKeyBlocks { get; set; } = null!;

    public DbSet<PeerRequestNonceEntity> PeerRequestNonces { get; set; } = null!;

    /// <summary>The home server and id there of each remote account (not tenant-scoped).</summary>
    public DbSet<RemoteAccountEntity> RemoteAccounts { get; set; } = null!;

    public DbSet<TeamEntity> Teams { get; set; } = null!;

    public DbSet<TeamMemberEntity> TeamMembers { get; set; } = null!;

    public DbSet<TeamInviteEntity> TeamInvites { get; set; } = null!;

    public DbSet<TeamStaffInviteEntity> TeamStaffInvites { get; set; } = null!;

    public DbSet<TeamAccessLinkEntity> TeamAccessLinks { get; set; } = null!;

    public DbSet<TeamTenantAccessEntity> TeamTenantAccess { get; set; } = null!;

    public DbSet<TeamTenantAccessRoleEntity> TeamTenantAccessRoles { get; set; } = null!;

    public DbSet<TeamSiteStaffEntity> TeamSiteStaff { get; set; } = null!;

    public DbSet<TeamSiteDeclineEntity> TeamSiteDeclines { get; set; } = null!;

    public DbSet<TeamSiteBlockEntity> TeamSiteBlocks { get; set; } = null!;

    public DbSet<TeamGroupEntity> TeamGroups { get; set; } = null!;

    public DbSet<TeamGroupPersonEntity> TeamGroupPeople { get; set; } = null!;

    public DbSet<TeamGroupStaffEntity> TeamGroupStaff { get; set; } = null!;

    public DbSet<FlagRuleEntity> FlagRules { get; set; } = null!;

    public DbSet<PeopleViewEntity> PeopleViews { get; set; } = null!;

    public DbSet<MembershipRequestEntity> MembershipRequests { get; set; } = null!;

    public DbSet<CompressionLowSuggestionEntity> CompressionLowSuggestions { get; set; }

    // V4 Granular Models

    public DbSet<SensorGlucoseEntity> SensorGlucose { get; set; }

    public DbSet<MeterGlucoseEntity> MeterGlucose { get; set; }

    /// <summary>
    /// The tenant's ordered record of which IANA zone the person was in over time, used to convert
    /// fake-UTC connector data (e.g. Glooko) to true UTC.
    /// </summary>
    public DbSet<TimezoneTimelineEntity> TimezoneTimeline { get; set; }

    /// <summary>
    /// Device-clock offset evidence gathered by connectors — stored separately from
    /// <see cref="TimezoneTimeline"/> so derived knowledge never clobbers a user assertion.
    /// </summary>
    public DbSet<DeviceClockObservationEntity> DeviceClockObservations { get; set; }

    /// <summary>Submitted records answered but not stored; see <see cref="RejectedUploadEntity"/>.</summary>
    public DbSet<RejectedUploadEntity> RejectedUploads { get; set; }

    /// <summary>What the connectors could not read; see <see cref="ConnectorUnreadRecordEntity"/>.</summary>
    public DbSet<ConnectorUnreadRecordEntity> ConnectorUnreadRecords { get; set; }

    public DbSet<CalibrationEntity> Calibrations { get; set; }

    public DbSet<BolusEntity> Boluses { get; set; }

    /// <summary>
    /// Discrete long-acting basal insulin injection records (MDI; v4 granular model).
    /// </summary>
    public DbSet<BasalInjectionEntity> BasalInjections { get; set; }

    public DbSet<SitePlacementEntity> SitePlacements { get; set; }

    public DbSet<AidConfigurationEntity> AidConfigurations { get; set; }

    public DbSet<CarbIntakeEntity> CarbIntakes { get; set; }

    public DbSet<BGCheckEntity> BGChecks { get; set; }

    public DbSet<NoteEntity> Notes { get; set; }

    /// <summary>Manually-entered lab HbA1c results, compared against the computed eHbA1c estimate.</summary>
    public DbSet<LabHbA1cResultEntity> LabHbA1cResults { get; set; }

    /// <summary>Saved custom reports: a name and a report spec each.</summary>
    public DbSet<ReportSpecEntity> ReportSpecs { get; set; }

    /// <summary>A person's goals, each a period fact compared with a value.</summary>
    public DbSet<GoalEntity> Goals { get; set; }

    /// <summary>The record of each goal: who set, proposed, agreed to, declined or retired it, and when it was reached.</summary>
    public DbSet<GoalEventEntity> GoalEvents { get; set; }

    /// <summary>Public year-in-review links: frozen, stripped snapshots served by token.</summary>
    public DbSet<WrappedLinkEntity> WrappedLinks { get; set; }

    public DbSet<WrappedLinkImageEntity> WrappedLinkImages { get; set; }

    /// <summary>The platform table a public year-in-review token resolves through, before any tenant is known.</summary>
    public DbSet<WrappedLinkRouteEntity> WrappedLinkRoutes { get; set; }

    public DbSet<DeviceEventEntity> DeviceEvents { get; set; }

    public DbSet<BolusCalculationEntity> BolusCalculations { get; set; }

    public DbSet<ApsSnapshotEntity> ApsSnapshots { get; set; }

    public DbSet<PumpSnapshotEntity> PumpSnapshots { get; set; }

    public DbSet<UploaderSnapshotEntity> UploaderSnapshots { get; set; }

    public DbSet<SensorStateReportEntity> SensorStateReports { get; set; }

    public DbSet<DeviceStatusExtrasEntity> DeviceStatusExtras { get; set; }

    public DbSet<DeviceEntity> Devices { get; set; }

    public DbSet<TempBasalEntity> TempBasals { get; set; }

    public DbSet<ProfileActivationEntity> ProfileActivations { get; set; }

    // V4 Profile Decomposition Models

    public DbSet<TherapySettingsEntity> TherapySettings { get; set; }

    public DbSet<BasalScheduleEntity> BasalSchedules { get; set; }

    public DbSet<CarbRatioScheduleEntity> CarbRatioSchedules { get; set; }

    public DbSet<SensitivityScheduleEntity> SensitivitySchedules { get; set; }

    public DbSet<TargetRangeScheduleEntity> TargetRangeSchedules { get; set; }

    public DbSet<RemoteControlRegistrationEntity> RemoteControlRegistrations { get; set; }

    /// <summary>When each tenant's remote-control registrations last changed, deletes included.</summary>
    public DbSet<RemoteControlChangeEntity> RemoteControlChanges { get; set; }

    // V4 Patient Profile Models

    public DbSet<PatientRecordEntity> PatientRecords { get; set; }

    public DbSet<PatientDeviceEntity> PatientDevices { get; set; }

    public DbSet<PatientInsulinEntity> PatientInsulins { get; set; }

    // Multitenancy entities

    public DbSet<TenantEntity> Tenants { get; set; } = null!;

    public DbSet<TenantMemberEntity> TenantMembers { get; set; } = null!;

    public DbSet<TenantRoleEntity> TenantRoles { get; set; } = null!;

    public DbSet<TenantMemberRoleEntity> TenantMemberRoles { get; set; } = null!;

    public DbSet<TenantMemberReasonEntity> TenantMemberReasons { get; set; } = null!;

    public DbSet<TenantMemberReasonRoleEntity> TenantMemberReasonRoles { get; set; } = null!;

    // Alert Engine entities

    public DbSet<AlertRuleEntity> AlertRules { get; set; }

    public DbSet<AlertConditionTimerEntity> AlertConditionTimers { get; set; }

    public DbSet<AlertConditionNotTrueEntity> AlertConditionNotTrue { get; set; }

    public DbSet<AlertTrackerStateEntity> AlertTrackerState { get; set; }

    public DbSet<AlertEvaluatedReadingEntity> AlertEvaluatedReadings { get; set; }

    public DbSet<AlertExcursionEntity> AlertExcursions { get; set; }

    public DbSet<AlertHoldBackEntity> AlertHoldBacks { get; set; }

    public DbSet<AlertExcursionEventEntity> AlertExcursionEvents { get; set; }

    public DbSet<AlertExcursionMuteEntity> AlertExcursionMutes { get; set; }

    public DbSet<AlertExcursionReceiptEntity> AlertExcursionReceipts { get; set; }

    public DbSet<AlertShowingEntity> AlertShowings { get; set; }

    public DbSet<AlertInstanceEntity> AlertInstances { get; set; }

    public DbSet<AlertDeliveryEntity> AlertDeliveries { get; set; }

    public DbSet<AlertInviteEntity> AlertInvites { get; set; }

    public DbSet<AlertCustomSoundEntity> AlertCustomSounds { get; set; }

    /// <summary>
    /// The flat per-rule delivery channel list, in place of a schedule/escalation-step/step-channel chain.
    /// </summary>
    public DbSet<AlertRuleChannelEntity> AlertRuleChannels { get; set; }

    /// <summary>
    /// One row per tenant: the Do Not Disturb manual toggle, scheduled DND window, and timezone.
    /// </summary>
    public DbSet<TenantAlertSettingsEntity> TenantAlertSettings { get; set; }

    /// <summary>The messages of a Nocturne Relay outage to the fallback channels.</summary>
    public DbSet<RelayNoticeDeliveryEntity> RelayNoticeDeliveries { get; set; }

    /// <summary>
    /// Scoped Do Not Disturb windows (ADR 0004): independent per-scope mutes with client-supplied ids.
    /// </summary>
    public DbSet<DndWindowEntity> DndWindows { get; set; }

    /// <summary>
    /// Registered app installs (Prelude, Companion) that can be alert-engine actuation targets, with
    /// the capabilities each advertises.
    /// </summary>
    public DbSet<ClientDeviceEntity> ClientDevices { get; set; }

    public DbSet<AppPushTokenEntity> AppPushTokens { get; set; }

    public DbSet<ChatIdentityDirectoryEntry> ChatIdentityDirectory { get; set; }

    public DbSet<ChatIdentityPendingLinkEntity> ChatIdentityPendingLinks { get; set; }

    public DbSet<SubjectOidcIdentityEntity> SubjectOidcIdentities { get; set; }

    public DbSet<CoachMarkStateEntity> CoachMarkStates { get; set; }

    public DbSet<SetupHubItemEntity> SetupHubItems { get; set; }

    public DbSet<SetupHubAdditionEntity> SetupHubAdditions { get; set; }

    public DbSet<TranslationDraftEntity> TranslationDrafts { get; set; }

    public DbSet<ReadAccessLogEntity> ReadAccessLog { get; set; }

    public DbSet<TenantAuditConfigEntity> TenantAuditConfig { get; set; }

    public DbSet<TenantDataRetentionConfigEntity> TenantDataRetentionConfig { get; set; }

    public DbSet<TenantDemoConfigEntity> TenantDemoConfigs => Set<TenantDemoConfigEntity>();

    public DbSet<GoogleHealthGrantHolderEntity> GoogleHealthGrantHolders => Set<GoogleHealthGrantHolderEntity>();

    public DbSet<GoogleHealthWorkEntity> GoogleHealthWork => Set<GoogleHealthWorkEntity>();

    /// <summary>
    /// Configure the database model and relationships
    /// </summary>
    /// <param name="modelBuilder">The model builder to configure</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(NocturneDbContext).Assembly);

        ModelConventions.ConfigureSharedRecordIndexes(modelBuilder);

        ModelConventions.ConfigureDuplicateFlags(modelBuilder);

        ModelConventions.ConfigureListsStoredAsText(modelBuilder);

        ModelConventions.ConfigureLegacyIdCase(modelBuilder);

        ModelConventions.ConfigureCurrentTimestampDefaults(modelBuilder);

        // The TOTP shared secret is a permanent second factor, so the column holds a Data
        // Protection payload rather than the seed. Configured here rather than in its entity
        // configuration because the converter closes over a runtime-resolved protector.
        modelBuilder
            .Entity<TotpCredentialEntity>()
            .Property(e => e.SecretKey)
            .HasConversion(
                Security.TotpSecretProtection.CreateConverter(
                    Security.TotpSecretProtection.CreateProtector(ApplicationServices)));

        ConfigureTenantFilters(modelBuilder);
        ConfigureInferredSensorSessionFilter(modelBuilder);

        ModelConventions.ConfigureTenantCascadeDeletes(modelBuilder);

        Jsonb.Register(modelBuilder);
        LocalAccountFilter.Register(modelBuilder);
        StatisticsExclusions.Register(modelBuilder);

        // EF Core's default convention emits the C# property name verbatim for the column, which
        // would leave case-sensitive quoted "Id" columns in an otherwise snake_case schema. The
        // generator is a backstop for construction sites that leave Id unset; an Id EF does not
        // generate (one that is also a foreign key) is left alone.
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            if (entityType.FindProperty("Id") is not { } idProperty)
            {
                continue;
            }

            if (idProperty.GetColumnName() != "id")
            {
                idProperty.SetColumnName("id");
            }

            if (idProperty.ClrType == typeof(Guid)
                && idProperty.IsPrimaryKey()
                && idProperty.ValueGenerated == ValueGenerated.OnAdd)
            {
                idProperty.SetValueGeneratorFactory((_, _) => new GuidV7ValueGenerator());
            }
        }

        // Postgres normalizes jsonb on write (key order, whitespace), so a jsonb-backed string
        // read back never equals the app's compact serialization byte-for-byte. Compare these
        // columns semantically so an unchanged round-trip is not flagged as a modification.
        // Guarded on relational: the InMemory test provider has no column types (and no jsonb
        // normalization to compensate for).
        if (Database.IsRelational())
        {
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entityType.GetProperties())
                {
                    if (property.ClrType == typeof(string) && property.GetColumnType() == "jsonb")
                    {
                        property.SetValueComparer(JsonbStringComparer.Instance);
                    }
                }
            }
        }
    }

    /// <summary>The entity types the context declares a <see cref="DbSet{TEntity}"/> for.</summary>
    private static readonly Type[] MappedEntityTypes =
    [
        .. typeof(NocturneDbContext).GetProperties()
            .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .Select(p => p.PropertyType.GetGenericArguments()[0]),
    ];

    private static Type[] Implementing<TMarker>() => [.. MappedEntityTypes.Where(typeof(TMarker).IsAssignableFrom)];

    /// <summary>
    /// The tables a device status decomposes into (<see cref="V4RecordKind.DeviceStatus"/>): the APS,
    /// pump and uploader snapshots, upserted on the <see cref="ISyncDedupable"/> key, and the sensor
    /// state report, keyed by its status's correlation id.
    /// </summary>
    internal static readonly Type[] V4SnapshotEntities =
        [.. V4RecordTables.OfKind(V4RecordKind.DeviceStatus).Select(t => t.Entity)];

    /// <summary>
    /// The <see cref="IV4Entity"/> tables, whose legacy id is an insert-only dedup key. The snapshots
    /// belong here too: their sync-identifier uniqueness is filtered on a non-null identifier, which a
    /// legacy import never carries.
    /// </summary>
    internal static readonly Type[] V4LegacyIdRecordEntities = Implementing<IV4Entity>();

    /// <summary>
    /// The record tables that get the <c>(tenant_id, data_source, timestamp)</c> index: every source-owned
    /// table with an <see cref="IObservationTimestamped.Timestamp"/>. A connector watermarks some of them
    /// on their newest timestamp and none of the others, which share the index for a source's count.
    /// </summary>
    internal static readonly Type[] SourceTimestampIndexedEntities =
    [.. V4RecordTables.Attributed.Select(t => t.Entity)
        .Where(t => typeof(ISourcedEntity).IsAssignableFrom(t) && typeof(IObservationTimestamped).IsAssignableFrom(t))];

    /// <summary>
    /// The source-owned tables with no <see cref="IObservationTimestamped.Timestamp"/>, which the
    /// <see cref="SourceTimestampIndexedEntities"/> index cannot cover, so a source's count has its own
    /// <c>(tenant_id, data_source)</c> index.
    /// </summary>
    internal static readonly Type[] SourceCountedWithoutTimestampEntities =
    [.. V4RecordTables.All.Select(t => t.Entity)
        .Where(t => typeof(ISourcedEntity).IsAssignableFrom(t) && !typeof(IObservationTimestamped).IsAssignableFrom(t))];

    /// <summary>
    /// V4 record tables whose lists read one tenant newest-first by timestamp, then id on the tables
    /// that tie-break on it. The tables deduplication links are listed apart, in
    /// <see cref="V4VisibleSortedListEntities"/>.
    /// </summary>
    internal static readonly Type[] V4SortedListEntities =
    [
        typeof(MeterGlucoseEntity),
        typeof(CalibrationEntity),
        .. V4SnapshotEntities,
    ];

    /// <summary>
    /// The tables whose <see cref="TenantTimestampIndexedEntities"/> index sorts timestamp ascending,
    /// each with the reason.
    /// </summary>
    internal static readonly IReadOnlyDictionary<Type, string> TenantTimestampAscending = new Dictionary<Type, string>
    {
        [typeof(HeartRateEntity)] = "the index shipped ascending, and sorting it descending is a migration",
        [typeof(StepCountEntity)] = "the index shipped ascending, and sorting it descending is a migration",
    };

    /// <summary>
    /// The tables that get the unfiltered <c>(tenant_id, timestamp)</c> index, which serves a tenant's
    /// range reads by timestamp, live or with the deleted rows: every <see cref="V4RecordTables.All"/> table with an
    /// <see cref="IObservationTimestamped.Timestamp"/> but the <see cref="V4SortedListEntities"/>, which take the
    /// list index's columns instead (<c>_id_any</c>); and <see cref="DeviceStatusExtrasEntity"/>, which is no record
    /// table. No table has an index on the time alone: the planner prices it as if the tenant's rows were spread
    /// evenly through it, so for a tenant whose newest row is old it walks every other tenant's newer rows first.
    /// </summary>
    internal static readonly Type[] TenantTimestampIndexedEntities =
    [
        .. V4RecordTables.All.Select(t => t.Entity)
            .Where(t => typeof(IObservationTimestamped).IsAssignableFrom(t))
            .Except(V4SortedListEntities),
        typeof(DeviceStatusExtrasEntity),
    ];

    /// <summary>
    /// The <see cref="IDuplicateFlagged"/> <see cref="IV4TimeSeriesEntity"/> tables, whose lists read
    /// the same order as <see cref="V4SortedListEntities"/> over the rows
    /// <see cref="Extensions.ReadVisibilityFilter"/> shows. <see cref="TempBasalEntity"/>'s timestamp is
    /// its span start.
    /// </summary>
    internal static readonly Type[] V4VisibleSortedListEntities =
        [.. Implementing<IDuplicateFlagged>().Where(typeof(IV4TimeSeriesEntity).IsAssignableFrom)];

    /// <summary>
    /// V4 record tables a read ranges over one tenant by timestamp with its soft-deleted rows, which
    /// the partial list indexes leave out: the legacy window read that includes deleted rows
    /// (<c>ILegacyKeyedRepository.GetIncludingDeletedAsync</c>, on profile activations
    /// <c>LegacyProfileActivationTable.InWindow</c>, on sensor glucose
    /// <c>ISensorGlucoseRepository.GetForEntriesIncludingDeletedAsync</c>, and over the device status
    /// tables <c>IDeviceStatusGroupRepository.GetIncludingDeletedAsync</c>), and on sensor glucose the
    /// dedup unlinked read.
    /// </summary>
    internal static readonly Type[] V4DeletedInclusiveWindowEntities =
    [
        typeof(SensorGlucoseEntity),
        typeof(MeterGlucoseEntity),
        typeof(CalibrationEntity),
        typeof(BolusEntity),
        typeof(CarbIntakeEntity),
        typeof(TempBasalEntity),
        typeof(BGCheckEntity),
        typeof(NoteEntity),
        typeof(DeviceEventEntity),
        typeof(BolusCalculationEntity),
        typeof(ProfileActivationEntity),
        typeof(ApsSnapshotEntity),
        typeof(PumpSnapshotEntity),
        typeof(UploaderSnapshotEntity),
        typeof(DeviceStatusExtrasEntity),
    ];

    /// <summary>
    /// The <see cref="ILegacyIdentified"/> tables, each with the unique legacy-id index and its
    /// user-tombstone companion: <see cref="V4LegacyIdRecordEntities"/> and
    /// <see cref="StateSpanEntity"/>, which carries no decomposition correlation.
    /// </summary>
    internal static readonly Type[] LegacyIdKeyedEntities = Implementing<ILegacyIdentified>();

    /// <summary>
    /// The tables whose soft-deleted rows a tenant pages and counts, whoever deleted them
    /// (<c>V4CrudControllerBase.ListDeleted</c>).
    /// </summary>
    internal static readonly Type[] DeletedListedEntities =
        [.. V4RecordTables.OfKind(V4RecordKind.Glucose, V4RecordKind.Treatment).Select(t => t.Entity)];

    /// <summary>
    /// The device status and profile tables. No list shows their deleted rows, but a person releases those of a source
    /// (<see cref="Extensions.AuditedBulkDeleteExtensions.AuditedAllowReimportAsync{T}"/>).
    /// <c>GetServedDeletedDocumentIdsAsync</c> also looks through the deleted therapy settings.
    /// </summary>
    internal static readonly Type[] DeletedRowsReadEntities =
        [.. V3CollectionTables.Collections[V3Collection.DeviceStatus].Entities, .. V3CollectionTables.Collections[V3Collection.Profile].Entities];

    /// <summary>The tables <see cref="Repositories.DeletedTreatmentsReader"/> lists the user's deletes of.</summary>
    internal static readonly Type[] UserDeletedListedEntities =
    [
        typeof(BolusEntity),
        typeof(CarbIntakeEntity),
        typeof(BGCheckEntity),
        typeof(NoteEntity),
        typeof(DeviceEventEntity),
        typeof(BasalInjectionEntity),
        typeof(TempBasalEntity),
        typeof(StateSpanEntity),
    ];

    /// <summary>The tables a legacy treatment is stored in, whose rows a pull finds by the hash of their legacy id.</summary>
    internal static readonly Type[] WireHashedEntities = Implementing<IWireHashedKey>();

    /// <summary>
    /// The <see cref="LegacyIdKeyedEntities"/> an isValid:false upload asks for deleted rows of
    /// (<c>ILegacyKeyedRepository.GetDeletedLegacyIdsAsync</c>, <c>DecomposedTreatmentTable.DeletedAsync</c>):
    /// the entry and device status snapshot tables, the decomposed treatment tables, and the therapy
    /// settings a profile document is found by. Notes are left out, because their unfiltered
    /// <c>ix_notes_tenant_legacy_id_any</c> serves the lookup.
    /// </summary>
    internal static readonly Type[] DeletedLegacyIdLookupEntities =
    [
        typeof(TherapySettingsEntity),
        typeof(SensorGlucoseEntity),
        typeof(MeterGlucoseEntity),
        typeof(CalibrationEntity),
        typeof(ApsSnapshotEntity),
        typeof(PumpSnapshotEntity),
        typeof(UploaderSnapshotEntity),
        typeof(BolusEntity),
        typeof(TempBasalEntity),
        typeof(CarbIntakeEntity),
        typeof(BGCheckEntity),
        typeof(DeviceEventEntity),
        typeof(BolusCalculationEntity),
        typeof(ProfileActivationEntity),
    ];

    /// <summary>
    /// Correlated tables left without a <c>correlation_id</c> index because no hot read enters on
    /// it: on production the index went unscanned on each while it held hundreds of megabytes on
    /// the two largest record tables. The reads that do filter by correlation here are rare (the
    /// v4 correlation endpoint, adoption of a legacy id by correlation, write-back's sent-row
    /// lookup, the notes of a treatment group that moves) and every one is tenant-scoped, so it falls back to a tenant-leading index.
    /// </summary>
    internal static readonly Type[] V4CorrelationUnindexedEntities =
    [
        typeof(SensorGlucoseEntity),
        typeof(TempBasalEntity),
        typeof(NoteEntity),
    ];

    /// <summary>
    /// Tables looked up by the decomposition correlation, adding
    /// <see cref="DeviceStatusExtrasEntity"/> — which carries the correlation but no legacy id
    /// (see its <see cref="DeviceStatusExtrasEntity.CorrelationId"/>), so it cannot ride the
    /// <see cref="V4LegacyIdRecordEntities"/> list — less <see cref="V4CorrelationUnindexedEntities"/>.
    /// </summary>
    internal static readonly Type[] V4CorrelationIndexedEntities =
        [.. V4LegacyIdRecordEntities.Except(V4CorrelationUnindexedEntities), typeof(DeviceStatusExtrasEntity)];

    /// <summary>
    /// Tables a v3 history endpoint pages through <see cref="HistoryPage"/> on <c>sys_updated_at</c>:
    /// the V4 record tables the legacy treatment projection pages, the four tables a device status is
    /// decomposed into, the three glucose types the entry projection reads and the five
    /// profile-decomposition tables; and <see cref="BasalInjectionEntity"/> and
    /// <see cref="StateSpanEntity"/>, whose newest <c>sys_updated_at</c> the treatments last-modified
    /// read takes. State span history pages by category on
    /// <c>ix_state_spans_tenant_category_sys_updated_at</c>, not on this index.
    /// </summary>
    internal static readonly Type[] V4HistoryPagedEntities =
    [
        typeof(BolusEntity),
        typeof(BasalInjectionEntity),
        typeof(CarbIntakeEntity),
        typeof(BGCheckEntity),
        typeof(NoteEntity),
        typeof(DeviceEventEntity),
        typeof(TempBasalEntity),
        typeof(ProfileActivationEntity),
        typeof(StateSpanEntity),
        typeof(BolusCalculationEntity),
        typeof(ApsSnapshotEntity),
        typeof(PumpSnapshotEntity),
        typeof(UploaderSnapshotEntity),
        typeof(DeviceStatusExtrasEntity),
        typeof(SensorGlucoseEntity),
        typeof(MeterGlucoseEntity),
        typeof(CalibrationEntity),
        typeof(TherapySettingsEntity),
        typeof(BasalScheduleEntity),
        typeof(CarbRatioScheduleEntity),
        typeof(SensitivityScheduleEntity),
        typeof(TargetRangeScheduleEntity),
    ];

    /// <summary>
    /// <c>SET NULL</c> foreign keys on the high-volume record tables that most rows leave empty.
    /// The index only serves the referential action when a device, bolus calculation or APS
    /// snapshot is deleted, which never looks for a null, so it is filtered to the non-null rows.
    /// On production the columns are 67-100% null.
    /// </summary>
    internal static readonly (Type Entity, string Property)[] SparseForeignKeys =
    [
        (typeof(ApsSnapshotEntity), nameof(ApsSnapshotEntity.DeviceId)),
        (typeof(ApsSnapshotEntity), nameof(ApsSnapshotEntity.PatientDeviceId)),
        (typeof(PumpSnapshotEntity), nameof(PumpSnapshotEntity.DeviceId)),
        (typeof(PumpSnapshotEntity), nameof(PumpSnapshotEntity.PatientDeviceId)),
        (typeof(UploaderSnapshotEntity), nameof(UploaderSnapshotEntity.DeviceId)),
        (typeof(TempBasalEntity), nameof(TempBasalEntity.DeviceId)),
        (typeof(TempBasalEntity), nameof(TempBasalEntity.PatientDeviceId)),
        (typeof(TempBasalEntity), nameof(TempBasalEntity.ApsSnapshotId)),
        (typeof(BolusEntity), nameof(BolusEntity.DeviceId)),
        (typeof(BolusEntity), nameof(BolusEntity.PatientDeviceId)),
        (typeof(BolusEntity), nameof(BolusEntity.ApsSnapshotId)),
        (typeof(BolusEntity), nameof(BolusEntity.BolusCalculationId)),
    ];

    /// <summary>The <see cref="IProfileScopedEntity"/> tables, read as (tenant, profile, newest-first).</summary>
    internal static readonly Type[] V4ProfileNamedEntities = Implementing<IProfileScopedEntity>();

    /// <summary>
    /// The <see cref="ISyncDedupable"/> tables, each with the partial unique upsert-key index, so
    /// declaring the interface on a table is a migration. Every entity a
    /// <see cref="Repositories.V4.SyncKeyedRepositoryBase{TModel,TEntity}"/> serves must be here, so
    /// its keyed delete names at most one live row. A table carrying the two columns without the
    /// interface gets no such index.
    /// </summary>
    internal static readonly Type[] SyncDedupedEntities = Implementing<ISyncDedupable>();

    /// <summary>
    /// The marker-declared timestamp columns, by the marker that declares them. Every column here
    /// gets a <c>CURRENT_TIMESTAMP</c> default, so a write that bypasses <see cref="UpdateTimestamps"/>
    /// — raw SQL, <c>ExecuteUpdate</c>-style bulk paths, a manual fix in psql — still lands a real
    /// time rather than <c>0001-01-01</c> in a non-nullable column.
    /// </summary>
    internal static readonly (Type Marker, string Property)[] MarkerTimestampColumns =
    [
        (typeof(ISystemCreated), nameof(ISystemCreated.SysCreatedAt)),
        (typeof(ISystemTimestamped), nameof(ISystemTimestamped.SysUpdatedAt)),
        (typeof(IEntityCreated), nameof(IEntityCreated.CreatedAt)),
        (typeof(IEntityTimestamped), nameof(IEntityTimestamped.UpdatedAt)),
    ];

    /// <summary>
    /// The timestamp columns outside <see cref="MarkerTimestampColumns"/> whose database default is
    /// also <c>CURRENT_TIMESTAMP</c>, grouped by the column the default lands on: tables that carry
    /// the default without declaring the marker for it, and three off-convention column names that
    /// each govern a single table. Adding a table here is a migration.
    /// </summary>
    internal static readonly (string Property, Type[] Entities)[] CurrentTimestampDefaults =
    [
        (nameof(IEntityCreated.CreatedAt),
        [
            typeof(AlertCustomSoundEntity),
            typeof(AlertDeliveryEntity),
            typeof(AlertInviteEntity),
            typeof(AlertRuleChannelEntity),
            typeof(AlertRuleEntity),
            typeof(ClientDeviceEntity),
            typeof(DndWindowEntity),
            typeof(InAppNotificationEntity),
            typeof(MutationAuditLogEntity),
            typeof(ReadAccessLogEntity),
            typeof(SubjectAvatarEntity),
            typeof(TenantAlertSettingsEntity),
            typeof(TenantDataRetentionConfigEntity),
        ]),
        (nameof(IEntityTimestamped.UpdatedAt),
        [
            typeof(AlertRuleEntity),
            typeof(AlertTrackerStateEntity),
            typeof(ClientDeviceEntity),
            typeof(ClockFaceEntity),
            typeof(TenantAlertSettingsEntity),
            typeof(TenantDataRetentionConfigEntity),
        ]),
        (nameof(SubjectRoleEntity.AssignedAt), [typeof(SubjectRoleEntity)]),
        (nameof(OAuthRefreshTokenEntity.IssuedAt), [typeof(OAuthRefreshTokenEntity)]),
        (nameof(ClientDeviceEntity.LastSeenAt), [typeof(ClientDeviceEntity)]),
    ];

    /// <summary>
    /// Keys <paramref name="entity"/> on <c>(TenantId, Id)</c>. The writer derives these ids from the
    /// client's record id, and two tenants fed from one upstream send the same one. Every lookup by id
    /// is tenant-filtered, so a global key would reject the second tenant's row without either tenant
    /// seeing why. EF generates no value for a member of a composite key by convention, so <c>Id</c>
    /// is marked generated to keep the UUID v7 backstop in <see cref="OnModelCreating"/>, and
    /// <c>TenantId</c> takes <see cref="ResolvedTenantValueGenerator"/>.
    /// </summary>
    internal static void ScopeKeyToTenant<TEntity>(EntityTypeBuilder<TEntity> entity)
        where TEntity : class, ITenantScoped
    {
        entity.HasKey(nameof(ITenantScoped.TenantId), "Id");
        entity.Property<Guid>(nameof(ITenantScoped.TenantId)).HasValueGenerator<ResolvedTenantValueGenerator>();
        entity.Property<Guid>("Id").ValueGeneratedOnAdd();
    }

    /// <summary>
    /// Saves all changes made in this context to the database
    /// </summary>
    /// <returns>The number of state entries written to the database</returns>
    public override int SaveChanges()
    {
        var autoDetectChanges = DetectChangesOnceForSave();
        var opened = false;
        try
        {
            if (MustOpenBeforeStamping())
            {
                Database.OpenConnection();
                opened = true;
            }

            UpdateTimestamps();
            return base.SaveChanges();
        }
        finally
        {
            ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
            if (opened)
                Database.CloseConnection();
        }
    }

    /// <summary>
    /// Asynchronously saves all changes made in this context to the database
    /// </summary>
    /// <param name="cancellationToken">A cancellation token to observe while waiting for the task to complete</param>
    /// <returns>A task that represents the asynchronous save operation. The task result contains the number of state entries written to the database</returns>
    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        var autoDetectChanges = DetectChangesOnceForSave();
        var opened = false;
        try
        {
            if (MustOpenBeforeStamping())
            {
                await Database.OpenConnectionAsync(cancellationToken);
                opened = true;
            }

            UpdateTimestamps();
            var sites = _settlingSites ? null : SitePlacementSettlement.Read(ChangeTracker.Entries());
            return sites is not null && await SitePlacementSettlement.IsNeededAsync(this, sites, cancellationToken)
                ? await this.ExecuteInTransactionAsync(async token =>
                {
                    var saved = await SaveAsReadAsync(token);
                    await SitePlacementSettlement.SettleAsync(this, sites, token);
                    return saved;
                }, ct: cancellationToken)
                : await SaveAsReadAsync(cancellationToken);
        }
        catch
        {
            DetachPendingAuditRows();
            throw;
        }
        finally
        {
            ChangeTracker.AutoDetectChangesEnabled = autoDetectChanges;
            if (opened)
                await Database.CloseConnectionAsync();
        }
    }

    /// <summary><see cref="SaveStampedAsync"/>, which an edit under way makes at the versions it read (<see cref="RowsAsRead"/>).</summary>
    private async Task<int> SaveAsReadAsync(CancellationToken ct)
    {
        if (RowsAsRead.UnderWay is not { } edit)
            return await SaveStampedAsync(ct);

        List<EntityEntry> rows = [.. ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                && e.Entity is IIdentified && RowsAsRead.VersionProperty(e.Metadata.ClrType) is not null)];
        List<EntityEntry> stored = [.. rows.Where(e => e.State != EntityState.Added)];
        foreach (var entry in stored)
            edit.Check(
                entry.Metadata.ClrType, ((IIdentified)entry.Entity).Id,
                (DateTime)entry.Property(RowsAsRead.VersionProperty(entry.Metadata.ClrType)!).OriginalValue!);

        var saved = stored.Count == 0
            ? await SaveStampedAsync(ct)
            : await this.ExecuteInTransactionAsync(async token =>
            {
                foreach (var ofType in stored.GroupBy(e => e.Metadata.ClrType, e => ((IIdentified)e.Entity).Id))
                    await edit.HoldAsync(this, ofType.Key, [.. ofType], token);
                return await SaveStampedAsync(token);
            }, ct: ct);
        foreach (var entry in rows)
            edit.Wrote((IIdentified)entry.Entity);
        return saved;
    }

    private Task<int> SaveStampedAsync(CancellationToken ct) => HistoryClamped && InsertsOnly()
        ? this.WriteWithHistoryClampLiftedAsync(token => base.SaveChangesAsync(token), ct)
        : base.SaveChangesAsync(ct);

    private bool _settlingSites;

    /// <summary>Runs <paramref name="work"/>, whose own saves are the settlement of the placements and start no other.</summary>
    internal async Task<T> WithoutSiteSettlementAsync<T>(Func<Task<T>> work)
    {
        var settling = _settlingSites;
        _settlingSites = true;
        try
        {
            return await work();
        }
        finally
        {
            _settlingSites = settling;
        }
    }

    /// <summary>
    /// Whether the save only inserts, which <see cref="SaveChangesAsync(CancellationToken)"/> runs with
    /// the member history clamp lifted (<see cref="HistoryClampLiftExtensions"/>): an insert reaches no
    /// existing row, so the lift only lets a clamped member record a row dated before the window. A
    /// save that also updates or deletes keeps the clamp, since an entity attached by key rather than
    /// read could name a row the clamp hides.
    /// </summary>
    private bool InsertsOnly()
    {
        var added = false;
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                return false;
            added |= entry.State == EntityState.Added;
        }

        return added;
    }

    /// <summary>
    /// Whether a save must take its connection before it stamps: a stamp taken while it waits for a
    /// pooled connection would fall behind rows other saves commit in the meantime, which a v3 history
    /// client could be moved past (<see cref="HistoryHorizon"/>). A connection the caller already
    /// opened, or a save with nothing to write, needs none; a connection opened here is closed here,
    /// since EF leaves one it did not open to whoever opened it.
    /// </summary>
    private bool MustOpenBeforeStamping() =>
        Database.IsNpgsql()
        && ChangeTracker.HasChanges()
        && Database.GetDbConnection().State != System.Data.ConnectionState.Open;

    /// <summary>
    /// Drops the audit rows of a save that did not complete, so a retry on the same context does
    /// not write them twice. It runs from <see cref="SaveChangesAsync(CancellationToken)"/> rather
    /// than an interceptor hook because EF reports a <see cref="DbUpdateConcurrencyException"/>
    /// to no interceptor failure hook. Every <see cref="MutationAuditLogEntity"/>
    /// still <c>Added</c> belongs to the failed save: <see cref="Interceptors.MutationAuditInterceptor"/>
    /// adds its rows during it, and <see cref="Extensions.AuditedBulkDeleteExtensions"/> adds its own
    /// immediately before it, inside the same transaction as the delete they describe.
    /// </summary>
    private void DetachPendingAuditRows()
    {
        var pending = ChangeTracker.Entries<MutationAuditLogEntity>()
            .Where(e => e.State == EntityState.Added)
            .ToList();

        foreach (var entry in pending)
            entry.State = EntityState.Detached;
    }

    /// <summary>
    /// Runs the single change-detection pass a save needs, then disables auto-detection for the
    /// rest of it. Enabled, detection repeats for every <c>ChangeTracker.Entries()</c> call in the
    /// pipeline — <see cref="UpdateTimestamps"/>, then
    /// <see cref="Interceptors.MutationAuditInterceptor"/>, then EF's own pass — and every pass
    /// re-parses two <c>JsonDocument</c>s per jsonb column of every entity whose value keeps
    /// comparing equal, through <see cref="JsonbStringComparer"/>. The cost of detecting once is
    /// that a modification made after this point must be recorded through the change tracker;
    /// see <see cref="Stamp"/>.
    /// A caller that has already disabled detection keeps its own contract: nothing is detected on
    /// its behalf and its value is what gets restored.
    /// </summary>
    /// <returns>The value <c>AutoDetectChangesEnabled</c> must be restored to once the save ends.</returns>
    private bool DetectChangesOnceForSave()
    {
        var wasEnabled = ChangeTracker.AutoDetectChangesEnabled;
        if (wasEnabled)
        {
            ChangeTracker.DetectChanges();
            ChangeTracker.AutoDetectChangesEnabled = false;
        }

        return wasEnabled;
    }

    private void UpdateTimestamps() => StampForSave(ChangeTracker.Entries());

    /// <summary>
    /// Writes what a save writes on <paramref name="entries"/> before it sends them: system tracking
    /// timestamps, tenant ownership, and the other per-row stamps.
    /// </summary>
    internal void StampForSave(IEnumerable<EntityEntry> entries)
    {
        var utcNow = NowAtStoredPrecision();
        // Column types are a relational concept: asking the InMemory provider for one throws.
        var isRelational = Database.IsRelational();
        var stampedUpdated = new Dictionary<Type, int>();

        foreach (var entry in entries)
        {
            var isAdded = entry.State == EntityState.Added;

            EnforceTenantOwnership(entry, isAdded);
            CutToStored(entry, isRelational);
            ApplyUpstreamFingerprint(entry);
            ApplyWrittenLive(entry);
            if (entry.Entity is IMovedRow { Moved: true } and ISoftDeletable { DeletedAt: null })
                entry.Property(nameof(IMovedRow.Moved)).CurrentValue = false;
            ApplyLegacyIdCase(entry);
            if (isAdded && entry.Entity is IWriterStamped { WriterGrantId: null } written)
                written.WriterGrantId = AuditContext?.WriterGrantId;
            if (isAdded && entry.Entity is IMemberStamped { CreatedBySubjectId: null } authored && AuditContext.IsPerson())
                authored.CreatedBySubjectId = AuditContext!.SubjectId;

            // Update timestamps are stamped on insert and on real modifications only. An
            // unchanged tracked row is left alone rather than rewritten on every save, and a row
            // whose only modified properties are these bookkeeping timestamps (a deliberate
            // "touch") keeps the value the caller assigned.
            var stampUpdated = isAdded || HasNonTimestampModification(entry);

            // System tracking columns (sys_created_at / sys_updated_at) on tenant data.
            if (isAdded && entry.Entity is ISystemCreated systemCreated)
            {
                systemCreated.SysCreatedAt = utcNow;
            }
            if (stampUpdated && entry.Entity is ISystemTimestamped)
            {
                var entityType = entry.Metadata.ClrType;
                var index = stampedUpdated.GetValueOrDefault(entityType);
                stampedUpdated[entityType] = index + 1;

                Stamp(
                    entry,
                    nameof(ISystemTimestamped.SysUpdatedAt),
                    StampAt(utcNow, index));
            }

            // Auth/identity tables use the created_at / updated_at convention instead.
            if (isAdded && entry.Entity is IEntityCreated entityCreated)
            {
                entityCreated.CreatedAt = utcNow;
            }
            if (stampUpdated && entry.Entity is IEntityTimestamped)
            {
                Stamp(entry, nameof(IEntityTimestamped.UpdatedAt), utcNow);
            }

            ApplyEntitySpecificTimestamps(entry, isAdded, stampUpdated, utcNow);
            ApplyWireHash(entry);
        }
    }

    /// <summary>
    /// Writes the fingerprint <see cref="UpstreamFingerprintScope"/> names for a tracked row. It goes
    /// through the change tracker, so a row the write otherwise left unchanged still gets it.
    /// </summary>
    private static void ApplyUpstreamFingerprint(EntityEntry entry)
    {
        if (entry.State is EntityState.Deleted or EntityState.Detached
            || entry.Entity is not IUpstreamFingerprinted row
            || row.UpstreamKey is not { } key
            || !UpstreamFingerprintScope.TryGet(row.UpstreamSource, key, out var fingerprint)
            || row.UpstreamFingerprint == fingerprint
            // A restated meal still waits for its carbs document.
            || (fingerprint is null && StoredFingerprint.IsKeptForSplit(row.UpstreamFingerprint)))
            return;

        entry.Property(nameof(IUpstreamFingerprinted.UpstreamFingerprint)).CurrentValue = fingerprint;
    }

    /// <summary>
    /// Brings the text (<see cref="StripNulCharacters"/>) and the record times
    /// (<see cref="V4RecordTables.CutRecordTimes"/>) of a row a save inserts or modifies into the form it stores. An
    /// upsert calls it before it asks whether the row changed, so a record sent again with a text or a time the
    /// store cut is unchanged.
    /// </summary>
    internal void CutToStored(EntityEntry entry) => CutToStored(entry, Database.IsRelational());

    private void CutToStored(EntityEntry entry, bool isRelational)
    {
        if (entry.State is not (EntityState.Added or EntityState.Modified))
            return;

        StripNulCharacters(entry, isRelational, ReportTruncation);
        V4RecordTables.CutRecordTimes(entry);
    }

    /// <summary>
    /// Stores the legacy id of a row a save inserts or modifies under <see cref="LegacyIdCase.Stored"/>, a profile row's
    /// under <see cref="LegacyIdCase.StoredDocumentKey"/>.
    /// </summary>
    private static void ApplyLegacyIdCase(EntityEntry entry)
    {
        if (entry.State is EntityState.Added or EntityState.Modified
            && entry.Entity is ILegacyIdentified { LegacyId: { } legacyId }
            && LegacyKeyCase.Stored(entry.Entity.GetType(), legacyId) is { } stored
            && stored != legacyId)
            entry.Property(nameof(ILegacyIdentified.LegacyId)).CurrentValue = stored;
    }

    /// <summary>Keeps the stored hashes of a legacy id in step with it (<see cref="IWireHashedKey"/>).</summary>
    private static void ApplyWireHash(EntityEntry entry)
    {
        if (entry.State is not (EntityState.Added or EntityState.Modified) || entry.Entity is not IWireHashedKey row)
            return;

        entry.Property(nameof(IWireHashedKey.LegacyIdHash)).CurrentValue = MongoObjectId.HashOf(row.LegacyId);
        if (row is CarbIntakeEntity)
            entry.Property(nameof(CarbIntakeEntity.SplitCarbsHash)).CurrentValue = PreBolusSplit.WriteBackCarbsHash(row.LegacyId);
    }

    /// <summary>Marks a row a live write inserts or modifies, per <see cref="LiveWriteScope"/>.</summary>
    private static void ApplyWrittenLive(EntityEntry entry)
    {
        if (entry.State is EntityState.Added or EntityState.Modified
            && entry.Entity is IWriteBackTracked { WrittenLive: false }
            && LiveWriteScope.MarksRows)
            entry.Property(nameof(IWriteBackTracked.WrittenLive)).CurrentValue = true;
    }

    /// <summary>
    /// Writes a timestamp through the change tracker, which is how a modified row's stamp reaches
    /// the UPDATE now that <see cref="DetectChangesOnceForSave"/> has turned auto-detection off.
    /// Only the modify path needs it: an added row is inserted from its CLR values whatever the
    /// modified flags say, so those stamps are plain assignments.
    /// </summary>
    private static void Stamp(EntityEntry entry, string propertyName, object value)
        => entry.Property(propertyName).CurrentValue = value;

    /// <summary>
    /// True if the entry has a modified property other than the update-timestamp bookkeeping
    /// columns managed by <see cref="UpdateTimestamps"/>. An upstream fingerprint is bookkeeping
    /// too: v3 history clients page on the update stamp, and a fingerprint-only write must not send
    /// them every row again.
    /// </summary>
    private static bool HasNonTimestampModification(EntityEntry entry)
        => entry.State == EntityState.Modified && HasModificationBesideStamps(entry, countFingerprint: false);

    /// <summary>
    /// Whether a save would write nothing to the row of <paramref name="entry"/>, a tracked entity
    /// just assigned to: no property is modified but the update stamps the save itself manages. The
    /// fingerprint the open <see cref="UpstreamFingerprintScope"/> names is applied first, as the save
    /// applies it, so a row whose fingerprint alone differs is still written. So is a row the write gives a site,
    /// which the save stores as its placement.
    /// </summary>
    internal static bool WritesNothing(EntityEntry entry)
    {
        ApplyUpstreamFingerprint(entry);
        return entry.Entity is not ISiteSource { InlineSite: not null } && !HasModificationBesideStamps(entry, countFingerprint: true);
    }

    private static bool HasModificationBesideStamps(EntityEntry entry, bool countFingerprint)
        => entry.Properties.Any(p =>
            p.IsModified
            && p.Metadata.Name != nameof(ISystemTimestamped.SysUpdatedAt)
            && p.Metadata.Name != nameof(IEntityTimestamped.UpdatedAt)
            && p.Metadata.Name != nameof(IWriteBackTracked.WrittenLive)
            && (countFingerprint || p.Metadata.Name != nameof(IUpstreamFingerprinted.UpstreamFingerprint)));

    /// <summary>
    /// Enforces tenant ownership on a tracked entity: stamps the resolved tenant on new
    /// rows and blocks cross-tenant modifications.
    /// </summary>
    private void EnforceTenantOwnership(EntityEntry entry, bool isAdded)
    {
        if (entry.Entity is not ITenantScoped tenantScoped)
        {
            return;
        }

        if (isAdded)
        {
            if (tenantScoped.TenantId == Guid.Empty && TenantId != Guid.Empty)
            {
                tenantScoped.TenantId = TenantId;
            }
            else if (tenantScoped.TenantId == Guid.Empty)
            {
                throw new InvalidOperationException(
                    $"Cannot save {entry.Entity.GetType().Name} without a TenantId. " +
                    "Ensure tenant context is resolved before writing data.");
            }
        }
        else if (entry.State == EntityState.Modified
            && TenantId != Guid.Empty
            && tenantScoped.TenantId != TenantId)
        {
            throw new InvalidOperationException(
                $"Cannot modify {entry.Entity.GetType().Name} belonging to tenant " +
                $"{tenantScoped.TenantId} from tenant context {TenantId}.");
        }
    }

    private void ReportTruncation(EntityEntry entry, string property, int length) =>
        (_truncationLogger ??= this.GetService<ILoggerFactory>().CreateLogger<NocturneDbContext>())
            .LogTruncated(entry.Metadata.GetTableName() ?? entry.Metadata.ClrType.Name, property, length);

    private ILogger? _truncationLogger;

    /// <summary>
    /// The string-mapped properties of an entity type, each flagged with whether its column is
    /// jsonb and, for a <see cref="FitToColumnAttribute"/> one, the length it is cut to, so the
    /// model metadata is read once per type rather than once per row.
    /// </summary>
    private static readonly ConcurrentDictionary<IEntityType, (string Name, bool IsJsonb, int? Fit)[]> StringColumns = new();

    /// <summary>
    /// The six-character JSON escape for U+0000, matched only where the backslash opening it is
    /// preceded by an even number of backslashes. An odd count is an escaped backslash followed by
    /// the literal text u0000, which is a valid jsonb value and must survive.
    /// </summary>
    private static readonly Regex JsonNulEscape = new(@"(?<!\\)((?:\\\\)*)\\u0000", RegexOptions.Compiled);

    /// <summary>
    /// Strips NUL characters out of the string columns of a row about to be written. Legacy
    /// Nightscout records carry an embedded U+0000 in string fields — a device name from some old
    /// uploaders — which Mongo and JSON both accept; Postgres rejects the raw byte in a text column
    /// (22021) and the escape sequence in a jsonb one (22P05), failing the whole insert batch the
    /// row happens to land in. Runs in the SaveChanges walk, before any interceptor sees the entry,
    /// so audit snapshots record what is actually persisted. Unpaired surrogates become U+FFFD in
    /// the same pass (<see cref="StorableText"/>), and a <see cref="FitToColumnAttribute"/> column is
    /// cut to its length.
    /// </summary>
    private static void StripNulCharacters(
        EntityEntry entry, bool isRelational, Action<EntityEntry, string, int> onTruncated)
    {
        var columns = StringColumns.GetOrAdd(
            entry.Metadata,
            static (entityType, relational) =>
                [.. entityType.GetProperties()
                    .Where(p => p.ClrType == typeof(string))
                    .Select(p => (
                        p.Name,
                        IsJsonb: relational && p.GetColumnType() == "jsonb",
                        Fit: p.PropertyInfo?.IsDefined(typeof(FitToColumnAttribute), inherit: true) == true
                            ? p.GetMaxLength()
                            : null))],
            isRelational);

        foreach (var (name, isJsonb, fit) in columns)
        {
            var property = entry.Property(name);
            if (property.CurrentValue is not string value)
            {
                continue;
            }

            var stripped = StorableText.ReplaceUnpairedSurrogates(
                value.Contains('\0') ? value.Replace("\0", string.Empty) : value);
            if (isJsonb && stripped.Contains(@"\u0000", StringComparison.Ordinal))
            {
                stripped = JsonNulEscape.Replace(stripped, "$1");
            }

            if (fit is { } length && stripped.Length > length)
            {
                stripped = ColumnText.Fit(stripped, length);
                onTruncated(entry, name, length);
            }

            if (!string.Equals(stripped, value, StringComparison.Ordinal))
            {
                property.CurrentValue = stripped;
                if (entry.State is EntityState.Modified && property.Metadata.GetValueComparer().Equals(property.OriginalValue, stripped))
                    property.IsModified = false;
            }
        }
    }

    /// <summary>
    /// Applies timestamps for the few entities whose columns do not follow either the
    /// sys_* or created_at/updated_at conventions covered by the marker interfaces.
    /// </summary>
    private static void ApplyEntitySpecificTimestamps(EntityEntry entry, bool isAdded, bool stampUpdated, DateTime utcNow)
    {
        switch (entry.Entity)
        {
            // Nullable updated_at, set alongside its ISystemTimestamped stamps.
            case ClockFaceEntity when stampUpdated:
                Stamp(entry, nameof(ClockFaceEntity.UpdatedAt), utcNow);
                break;
            // Mirror of sys_created_at on a DateTimeOffset column, set on insert only.
            case ConnectorConfigurationEntity connectorConfig when isAdded:
                connectorConfig.LastModified = utcNow;
                break;
            // Creation timestamp stored as issued_at, set on insert only.
            case OAuthRefreshTokenEntity oauthRefreshToken when isAdded:
                oauthRefreshToken.IssuedAt = utcNow;
                break;
        }
    }

    private void ConfigureInferredSensorSessionFilter(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DeviceEventEntity>().HasQueryFilter(
            InferredSensorSessionFilterKey, e => !e.InferenceHidden);
    }

    /// <summary>
    /// Applies the global query filters carried by every ITenantScoped entity: tenant isolation,
    /// plus the soft-delete predicate on the ISoftDeletable ones.
    /// Filters reference this.TenantId, which EF Core evaluates per query against the executing
    /// context.
    /// </summary>
    private void ConfigureTenantFilters(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            if (!typeof(ITenantScoped).IsAssignableFrom(entityType.ClrType))
                continue;

            var parameter = Expression.Parameter(entityType.ClrType, "e");
            var tenantIdProperty = Expression.Property(parameter, nameof(ITenantScoped.TenantId));
            var currentTenantId = Expression.Property(Expression.Constant(this), nameof(TenantId));
            var entityBuilder = modelBuilder.Entity(entityType.ClrType);

            // Keyed rather than anonymous filters: a hard purge has to lift the soft-delete
            // predicate without lifting tenant isolation with it (PurgeExtensions).
            entityBuilder.HasQueryFilter(
                TenantFilterKey,
                Expression.Lambda(Expression.Equal(tenantIdProperty, currentTenantId), parameter));

            if (!typeof(ISoftDeletable).IsAssignableFrom(entityType.ClrType))
                continue;

            var deletedAtProperty = Expression.Property(parameter, nameof(ISoftDeletable.DeletedAt));
            var nullValue = Expression.Constant(null, typeof(DateTime?));
            entityBuilder.HasQueryFilter(
                SoftDeleteFilterKey,
                Expression.Lambda(Expression.Equal(deletedAtProperty, nullValue), parameter));

            // Records whether the latest soft-delete was user-initiated. The soft-delete
            // dedup discriminator (SoftDeleteDedupExtensions) blocks connector resync from
            // re-creating a user-deleted row, while a system-sweep delete stays re-creatable.
            // A shadow property so it lands on every soft-deletable table without a per-entity edit.
            entityBuilder
                .Property<bool>(DeletedByUserProperty)
                .HasColumnName("deleted_by_user")
                .HasDefaultValue(false);

            if (PatientRecordRetention.Covers(entityType.ClrType))
                entityBuilder.Property<DateTime?>(ReleasedDeleteAtProperty).HasColumnName("released_delete_at");

            if (LoopRecords.Entities.Contains(entityType.ClrType))
            {
                entityBuilder
                    .Property<LoopWithholding>(LoopWithholdingProperty)
                    .HasColumnName("loop_withholding")
                    .HasDefaultValue(LoopWithholding.None);
            }
        }
    }
}
