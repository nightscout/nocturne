using Nocturne.API.Services.Realtime;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Audit;
using Nocturne.Infrastructure.Data.Logging;
using Nocturne.API.Services.Health;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.V4;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.API.Services.Uploads;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// Publishes profile, food, activity, state-span, system event, and note data received from
/// connectors into the Nocturne domain via the appropriate service and repository interfaces.
/// </summary>
/// <seealso cref="IMetadataPublisher"/>
internal sealed class MetadataPublisher : ConnectorPublisherBase, IMetadataPublisher
{
    private readonly IProfileWriteService _profileWriteService;
    private readonly IFoodService _foodService;
    private readonly IConnectorFoodEntryService _connectorFoodEntryService;
    private readonly IActivityService _activityService;
    private readonly IActivityDecomposer _activityDecomposer;
    private readonly IStateSpanService _stateSpanService;
    private readonly ISystemEventRepository _systemEventRepository;
    private readonly INoteRepository _noteRepository;
    private readonly IBodyWeightService _bodyWeightService;
    private readonly IStepCountService _stepCountService;
    private readonly IHeartRateService _heartRateService;
    private readonly ISleepService _sleepService;
    private readonly ITenantOwnerResolver _tenantOwnerResolver;
    private readonly IDecomposedActivityKeys _activityKeys;
    private readonly IProfileActivationRepository _profileActivations;
    private readonly ProfileActivationWriter _profileActivationWriter;
    private readonly IBasalScheduleRepository _basalSchedules;
    private readonly ITherapySettingsRepository _therapySettings;
    private readonly MutationAuditHorizon _auditHorizon;

    public MetadataPublisher(
        IProfileWriteService profileWriteService,
        IFoodService foodService,
        IConnectorFoodEntryService connectorFoodEntryService,
        IActivityService activityService,
        IActivityDecomposer activityDecomposer,
        IStateSpanService stateSpanService,
        ISystemEventRepository systemEventRepository,
        INoteRepository noteRepository,
        IBodyWeightService bodyWeightService,
        IStepCountService stepCountService,
        IHeartRateService heartRateService,
        ISleepService sleepService,
        ITenantOwnerResolver tenantOwnerResolver,
        ITenantAccessor tenantAccessor,
        IDecomposedActivityKeys activityKeys,
        IProfileActivationRepository profileActivations,
        ProfileActivationWriter profileActivationWriter,
        IBasalScheduleRepository basalSchedules,
        ITherapySettingsRepository therapySettings,
        MutationAuditHorizon auditHorizon,
        IAuditContext auditContext,
        PublishSkipTally skips,
        IDocumentProcessingService processing,
        ILogger<MetadataPublisher> logger,
        IRejectedUploadRecorder? rejected = null,
        TreatmentTelling? telling = null,
        ITreatmentService? treatments = null)
        : base(auditContext, skips, tenantAccessor, processing, logger, rejected, telling, treatments)
    {
        _profileActivations = profileActivations ?? throw new ArgumentNullException(nameof(profileActivations));
        _profileActivationWriter = profileActivationWriter ?? throw new ArgumentNullException(nameof(profileActivationWriter));
        _basalSchedules = basalSchedules ?? throw new ArgumentNullException(nameof(basalSchedules));
        _therapySettings = therapySettings ?? throw new ArgumentNullException(nameof(therapySettings));
        _auditHorizon = auditHorizon ?? throw new ArgumentNullException(nameof(auditHorizon));
        _profileWriteService = profileWriteService ?? throw new ArgumentNullException(nameof(profileWriteService));
        _foodService = foodService ?? throw new ArgumentNullException(nameof(foodService));
        _connectorFoodEntryService = connectorFoodEntryService ?? throw new ArgumentNullException(nameof(connectorFoodEntryService));
        _activityService = activityService ?? throw new ArgumentNullException(nameof(activityService));
        _activityDecomposer = activityDecomposer ?? throw new ArgumentNullException(nameof(activityDecomposer));
        _stateSpanService = stateSpanService ?? throw new ArgumentNullException(nameof(stateSpanService));
        _systemEventRepository = systemEventRepository ?? throw new ArgumentNullException(nameof(systemEventRepository));
        _noteRepository = noteRepository ?? throw new ArgumentNullException(nameof(noteRepository));
        _bodyWeightService = bodyWeightService ?? throw new ArgumentNullException(nameof(bodyWeightService));
        _stepCountService = stepCountService ?? throw new ArgumentNullException(nameof(stepCountService));
        _heartRateService = heartRateService ?? throw new ArgumentNullException(nameof(heartRateService));
        _sleepService = sleepService ?? throw new ArgumentNullException(nameof(sleepService));
        _tenantOwnerResolver = tenantOwnerResolver ?? throw new ArgumentNullException(nameof(tenantOwnerResolver));
        _activityKeys = activityKeys ?? throw new ArgumentNullException(nameof(activityKeys));
    }

    /// <summary>
    /// The subject a connector's food entries, and the match suggestions they raise, are attributed
    /// to. A sync has no user of its own, and the UI lists notifications by subject id.
    /// </summary>
    private async Task<string?> ResolveNotificationSubjectAsync(
        string source,
        CancellationToken cancellationToken)
    {
        if (!TenantAccessor.IsResolved)
        {
            Logger.LogWarning(
                "No tenant resolved while publishing for {Source}; cannot attribute its notifications",
                source);
            return null;
        }

        var subjectId = await _tenantOwnerResolver.GetOwnerSubjectIdAsync(
            TenantAccessor.TenantId, cancellationToken);

        if (subjectId == null)
        {
            Logger.LogWarning(
                "Tenant {TenantId} has no owner; {Source} food entries will import without match suggestions",
                TenantAccessor.TenantId,
                source);
        }

        return subjectId;
    }

    public async Task<bool> PublishProfilesAsync(
        IEnumerable<Profile> profiles,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var profileList = profiles.ToList();
        try
        {
            // A connector copies documents another server stored, so their remote-control fields are as old as the
            // documents are, which a registration made here since outranks. Profiles publish as Live on every sync, a
            // first full one included (ConnectorPublishRoutes), so the Backfill branch only guards a caller that says so.
            // Every connector sends each document whole, so a store a document stops carrying is deleted.
            var written = await _profileWriteService.ReplaceProfilesAsync(
                profileList,
                origin == WriteOrigin.Backfill ? RemoteControlStamp.None : RemoteControlStamp.DocumentTime,
                cancellationToken);
            RecordRefused(written.Rejected.Count);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, profileList, source);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> HoldsProfileAsync(string source, CancellationToken cancellationToken = default) =>
        (await _therapySettings.GetAsync(null, null, null, source, limit: 1, ct: cancellationToken)).Any();

    /// <inheritdoc />
    public async Task<IReadOnlyList<BasalSchedule>> GetStoredBasalSchedulesAsync(
        string source,
        IReadOnlyCollection<string> profileNames,
        CancellationToken cancellationToken = default)
    {
        var stored = new List<BasalSchedule>();
        foreach (var name in profileNames.Distinct(StringComparer.Ordinal))
            stored.AddRange((await _basalSchedules.GetByProfileNameAsync(name, cancellationToken))
                .Where(schedule => schedule.DataSource == source));
        return stored;
    }

    public async Task<bool> PublishFoodAsync(
        IEnumerable<Food> foods,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var foodList = foods.ToList();
        try
        {
            using (PushSystemAudit())
            {
                var written = await _foodService.CreateFoodAsync(foodList, FoodWriteMode.Native, cancellationToken);
                RecordRefused(written.Rejected.Count);
                Logger.LogSkippedDeleted(nameof(Food), written.SkippedDeleted);
                RecordSkippedDeleted(written.SkippedDeleted);
            }

            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, foodList, source);
            return false;
        }
    }

    public async Task<IReadOnlyList<ConnectorFoodEntry>?> PublishConnectorFoodEntriesAsync(
        IEnumerable<ConnectorFoodEntryImport> entries,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var entryList = entries.ToList();
        Purify(entryList);
        try
        {
            var subject = await ResolveNotificationSubjectAsync(source, cancellationToken);
            var storable = await WithoutRefusedAsync(entryList, UnstorableText.ReasonFor, UnstorableText.Of);
            using (PushSystemAudit())
            {
                return await _connectorFoodEntryService.ImportAsync(subject, storable, cancellationToken);
            }
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, entryList, source);
            return null;
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, StoredFoodEntry>> GetStoredFoodEntriesAsync(
        string source,
        CancellationToken cancellationToken = default)
        => _connectorFoodEntryService.GetStoredEntriesAsync(source, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, string?>> GetLinkedCarbIntakesAsync(
        IReadOnlyCollection<string> externalEntryIds,
        string source,
        CancellationToken cancellationToken = default)
        => _connectorFoodEntryService.GetLinkedCarbIntakesAsync(source, externalEntryIds, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, string?>> GetTakenFoodEntryIdsAsync(
        string source,
        IReadOnlyCollection<string> externalEntryIds,
        CancellationToken cancellationToken = default)
        => _connectorFoodEntryService.GetTakenIdsAsync(source, externalEntryIds, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, string>> GetMealNamesAsStoredAsync(
        IReadOnlyCollection<string> mealNames,
        CancellationToken cancellationToken = default)
    {
        var entries = mealNames.Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, name => new ConnectorFoodEntryImport { MealName = name }, StringComparer.Ordinal);
        Purify(entries.Values);
        return Task.FromResult<IReadOnlyDictionary<string, string>>(entries.ToDictionary(
            entry => entry.Key,
            entry => ColumnText.Fit(
                StorableText.ReplaceUnpairedSurrogates(entry.Value.MealName ?? string.Empty),
                ColumnLengths.ConnectorFoodEntry.MealName),
            StringComparer.Ordinal));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ConnectorFoodEntry>> GetFoodEntriesByIdAsync(
        IReadOnlyCollection<string> externalEntryIds,
        string source,
        CancellationToken cancellationToken = default)
        => _connectorFoodEntryService.GetByExternalIdsAsync(source, externalEntryIds, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>?> FindMissingConnectorFoodEntriesAsync(
        IEnumerable<string> presentExternalEntryIds,
        DateTimeOffset from,
        DateTimeOffset to,
        string source,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _connectorFoodEntryService.FindMissingAsync(
                source, from, to, presentExternalEntryIds, cancellationToken);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to compare connector food entries with {Source}", source);
            return null;
        }
    }

    public async Task<int?> ReconcileConnectorFoodEntriesAsync(
        IEnumerable<string> presentExternalEntryIds,
        DateTimeOffset from,
        DateTimeOffset to,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        try
        {
            var subject = await ResolveNotificationSubjectAsync(source, cancellationToken);
            using (PushSystemAudit())
            {
                return await _connectorFoodEntryService.MarkMissingAsDeletedAsync(
                    subject, source, from, to, presentExternalEntryIds, cancellationToken);
            }
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to reconcile connector food entries for {Source}", source);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<int> WithdrawConnectorFoodEntriesAsync(
        string source, IReadOnlySet<string> externalEntryIds, CancellationToken cancellationToken = default)
    {
        var subject = await ResolveNotificationSubjectAsync(source, cancellationToken);
        using (PushSystemAudit())
            return await _connectorFoodEntryService.MarkDeletedAsync(subject, source, externalEntryIds, cancellationToken);
    }

    public async Task<bool> PublishActivityAsync(
        IEnumerable<Activity> activities,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => await WriteActivityAsync(activities, source, origin, cancellationToken) is not null;

    /// <summary>
    /// Writes <paramref name="activities"/> as <paramref name="source"/>'s, each row carrying the
    /// fingerprint of the activity it came from (<see cref="UpstreamFingerprintScope"/>), which
    /// <see cref="PublishRecentActivityAsync"/> compares against.
    /// </summary>
    /// <returns>How many activities were written, or null when the write failed.</returns>
    private async Task<int?> WriteActivityAsync(
        IEnumerable<Activity> activities,
        string source,
        WriteOrigin origin,
        CancellationToken cancellationToken)
    {
        var activityList = activities.ToList();
        try
        {
            // Stamp the publishing connector so every decomposed destination (state spans, heart
            // rates, step counts) resolves to this connector's watermark.
            foreach (var activity in activityList)
                activity.DataSource = source;

            using var system = PushSystemAudit();
            using var scope = UpstreamFingerprintScope.Open(
                FingerprintsOf(activityList, source, a => a.DataSource, ActivityDecomposer.UpstreamFingerprint));
            // A live write sends what it changed itself.
            Task<BulkWrite<Activity>> CreateAsync() => _activityService.CreateActivitiesAsync(activityList, origin, cancellationToken);
            var written = origin == WriteOrigin.Live ? await CreateAsync() : await WritingAsync(CreateAsync);
            RecordRefused(written.Rejected.Count);
            return written.Count;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, activityList, source);
            return null;
        }
    }

    /// <inheritdoc />
    /// <remarks>Held ids and fingerprints are read as <see cref="IDecomposedActivityKeys"/> describes.</remarks>
    public async Task<int?> PublishRecentActivityAsync(
        IEnumerable<Activity> activities,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        List<Activity> selected;
        try
        {
            using (PushSystemAudit())
                selected = await SelectForRepublishAsync(
                    [.. activities.Where(a => a.Id is { Length: > 0 })], source, cancellationToken);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to compare recent activities with what is stored for {Source}", source);
            return null;
        }

        if (selected.Count == 0)
            return 0;

        return await WriteActivityAsync(selected, source, origin, cancellationToken);
    }

    /// <summary>
    /// The activities of <paramref name="activities"/> to write, by <see cref="ConnectorPublisherBase.SelectByFingerprintAsync{TRecord}"/>.
    /// One nothing holds is written, unless it is a write-back copy returning under the
    /// <see cref="ProcessableDocumentBase.UpstreamIdentifier"/> of a held record.
    /// </summary>
    private async Task<List<Activity>> SelectForRepublishAsync(
        List<Activity> activities, string source, CancellationToken cancellationToken)
    {
        if (activities.Count == 0)
            return [];

        return await SelectByFingerprintAsync(
            _activityKeys, source, activities, await _activityDecomposer.ReadPulledCopiesAsync(activities, cancellationToken),
            [], ActivityDecomposer.UpstreamFingerprint,
            (activity, held) => activity.UpstreamIdentifier is not { Length: > 0 } identifier || !held.Contains(identifier),
            alwaysWrite: null,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTime>> GetStoredActivityIdsAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        => _activityKeys.GetStoredFromSourceAsync(source, from, to, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Announced as the v1 delete announces its own (<see cref="IActivityService.AnnounceDeletedAsync"/>).</remarks>
    public async Task<int> DeleteActivityAsync(
        string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default)
    {
        IReadOnlySet<string> deleted;
        using (PushSystemAudit())
            deleted = await _activityKeys.DeleteFromSourceAsync(source, ids, cancellationToken);

        return await AnnounceDeletedActivitiesAsync(deleted);
    }

    /// <inheritdoc />
    public async Task<int> WithdrawActivitiesAsync(
        string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default)
    {
        var deleted = await DeletingAsync(async () => await _activityKeys.WithdrawUneditedSpansAsync(
            source, ids, await _auditHorizon.CompleteSinceAsync(cancellationToken), cancellationToken));

        return await AnnounceDeletedActivitiesAsync(deleted);
    }

    private async Task<int> AnnounceDeletedActivitiesAsync(IReadOnlySet<string> deleted)
    {
        if (deleted.Count > 0)
            await _activityService.AnnounceDeletedAsync(deleted);
        return deleted.Count;
    }

    /// <inheritdoc />
    public Task<int> WithdrawBodyWeightsAsync(
        string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default)
        => _bodyWeightService.WithdrawAsync(source, ids, cancellationToken);

    /// <inheritdoc />
    public Task<int> WithdrawStepCountsAsync(
        string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default)
        => SendingWithdrawnAsync(ids, () => _stepCountService.WithdrawAsync(source, ids, cancellationToken));

    /// <inheritdoc />
    public Task<int> WithdrawHeartRatesAsync(
        string source, IReadOnlySet<string> ids, CancellationToken cancellationToken = default)
        => SendingWithdrawnAsync(ids, () => _heartRateService.WithdrawAsync(source, ids, cancellationToken));

    /// <summary>Runs <paramref name="withdraw"/> of the rows <paramref name="ids"/>, of which those a person edited stay, and sends what it deleted.</summary>
    private async Task<int> SendingWithdrawnAsync(IReadOnlySet<string> ids, Func<Task<int>> withdraw)
    {
        var withdrawn = await withdraw();
        if (withdrawn > 0)
            await SendActivitiesDeletedAsync([.. ids.Select(id => new RowOfDelete(Guid.Parse(id), id))]);
        return withdrawn;
    }

    /// <inheritdoc />
    public Task<int> WithdrawSystemEventsAsync(
        string source, IReadOnlySet<string> originalIds, CancellationToken cancellationToken = default)
        => _systemEventRepository.DeleteFromSourceAsync(source, originalIds, cancellationToken);

    /// <remarks>
    /// A Profile span, as an instance before profile activations replays it, is published as the
    /// effective activation it records (<see cref="PublishProfileActivationsAsync"/>).
    /// </remarks>
    public async Task<bool> PublishStateSpansAsync(
        IEnumerable<StateSpan> stateSpans,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var spans = stateSpans.ToList();
        var profileSpans = spans.Where(s => s.Category == StateSpanCategory.Profile).ToList();
        Purify(spans.Where(s => s.Category != StateSpanCategory.Profile));
        if (profileSpans.Count > 0
            && !await PublishProfileActivationsAsync(
                profileSpans.Select(ConnectorProfileActivations.FromSpan), source, origin, cancellationToken))
            return false;

        try
        {
            using var system = PushSystemAudit();
            var withoutEnd = await WritingAsync(WriteAsync);
            if (withoutEnd > 0)
                Logger.LogWarning(
                    "{Count} state spans from {Source} were not written: each would leave a data exclusion with no end",
                    withoutEnd, source);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, spans, source);
            return false;
        }

        async Task<int> WriteAsync()
        {
            var withoutEnd = 0;
            foreach (var span in spans.Where(s => s.Category != StateSpanCategory.Profile))
            {
                // Source is the connector writing the row here, not one carried in the payload:
                // NocturneRemote replays another instance's spans verbatim, and honouring their
                // Source would advance a watermark the named connector never earned. A displaced
                // value is stashed so the remote origin stays recoverable.
                if (!string.IsNullOrEmpty(span.Source) && span.Source != source)
                {
                    span.Metadata ??= [];
                    span.Metadata[StateSpanMetadataExtensions.OriginSourceKey] = span.Source;
                }

                span.Source = source;
                try
                {
                    await WriteRefusingAsync(
                        span, source, () => _stateSpanService.UpsertStateSpanAsync(span, origin, cancellationToken));
                }
                catch (RecreationBlockedException)
                {
                    // A row of another source holds the span's id: the store logged and counted it.
                }
                catch (DataExclusionWithoutEndException)
                {
                    // Refused alone: a failed publish would send the same span again at every sync.
                    withoutEnd++;
                }
            }

            return withoutEnd;
        }
    }

    /// <remarks>
    /// Each activation is written oldest first and settled against its neighbours, so one published
    /// after an earlier sync's still-open activation ends it. One the user deleted stays deleted.
    /// </remarks>
    public async Task<bool> PublishProfileActivationsAsync(
        IEnumerable<ProfileActivation> activations,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var activationList = activations.OrderBy(a => a.StartTimestamp).ToList();
        Purify(activationList);
        try
        {
            foreach (var activation in activationList)
            {
                activation.DataSource = source;
                activation.Phase = ProfileActivationPhase.Effective;
                activation.Origin = ProfileActivationOrigin.Connector;
                var stored = string.IsNullOrEmpty(activation.SyncIdentifier)
                    ? null
                    : await _profileActivations.FindBySyncIdentifierAsync(source, activation.SyncIdentifier, cancellationToken);

                await _profileActivationWriter.WriteAsync(activation, stored, async settled =>
                {
                    try
                    {
                        var written = await WriteRefusingAsync(
                            [settled], source, async _ => (await _profileActivations.UpsertAsync(settled, origin, cancellationToken)).Record);
                        return written.FirstOrDefault();
                    }
                    catch (RecreationBlockedException)
                    {
                        return null;
                    }
                }, cancellationToken);
            }
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, activationList, source);
            return false;
        }
    }

    public async Task<bool> PublishSystemEventsAsync(
        IEnumerable<SystemEvent> systemEvents,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var systemEventList = systemEvents.ToList();
        Purify(systemEventList);
        try
        {
            var storable = await WithoutRefusedAsync(
                systemEventList, UnstorableText.ReasonFor, r => UnstorableText.Of(r, source));
            await _systemEventRepository.BulkUpsertAsync(storable, cancellationToken);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, systemEventList, source);
            return false;
        }
    }

    public Task<bool> PublishNotesAsync(
        IEnumerable<Note> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => PublishAsync(records, _noteRepository, source, origin, cancellationToken);

    public Task<bool> PublishBodyWeightsAsync(
        IEnumerable<BodyWeight> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => PublishSamplesAsync(
            records, r => UnstorableText.ReasonForKey(r.DataSource, r.SyncIdentifier), source,
            batch => _bodyWeightService.CreateBodyWeightsAsync(batch, origin, cancellationToken));

    public Task<bool> PublishStepCountsAsync(
        IEnumerable<StepCount> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => PublishSamplesAsync(
            records, r => UnstorableText.ReasonForKey(r.DataSource, r.SyncIdentifier), source,
            batch => _stepCountService.CreateStepCountsAsync(batch, origin, cancellationToken));

    public Task<bool> PublishHeartRatesAsync(
        IEnumerable<HeartRate> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => PublishSamplesAsync(
            records, r => UnstorableText.ReasonForKey(r.DataSource, r.SyncIdentifier), source,
            batch => _heartRateService.CreateHeartRatesAsync(batch, origin, cancellationToken));

    private async Task<bool> PublishSamplesAsync<TSample>(
        IEnumerable<TSample> records, Func<TSample, string?> reasonFor, string source,
        Func<IReadOnlyList<TSample>, Task<IEnumerable<TSample>>> create)
    {
        var list = records.ToList();
        try
        {
            list = await WithoutRefusedAsync(list, reasonFor, r => UnstorableText.Of(r, source));
            if (list.Count == 0) return true;

            using (PushSystemAudit())
                await WritingAsync(() => WriteRefusingAsync(list, source, create));

            Logger.LogDebug("Published {Count} {RecordType} records for {Source}", list.Count, typeof(TSample).Name, source);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, list, source);
            return false;
        }
    }

    /// <remarks>
    /// The sessions are written one by one through <see cref="ISleepService.UpsertSessionAsync"/>, the
    /// write the Oura and Google Health imports use, which finds an earlier copy by source and
    /// original id.
    /// </remarks>
    public async Task<bool> PublishSleepSessionsAsync(
        IEnumerable<SleepSession> records,
        string source,
        CancellationToken cancellationToken = default)
    {
        var list = records.ToList();
        Purify(list);
        try
        {
            if (list.Count == 0) return true;

            int skippedDeleted;
            using (PushSystemAudit())
                skippedDeleted = await WritingAsync(WriteAsync);

            RecordSkippedDeleted(skippedDeleted);
            return true;

            async Task<int> WriteAsync()
            {
                var skipped = 0;
                foreach (var session in list)
                {
                    session.DataSource = source;
                    try
                    {
                        await WriteRefusingAsync(
                            session, source, () => _sleepService.UpsertSessionAsync(session, cancellationToken));
                    }
                    catch (RecreationBlockedException)
                    {
                        skipped++;
                    }
                }

                return skipped;
            }
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, list, source);
            return false;
        }
    }

    /// <inheritdoc />
    public Task<DateTime?> GetLatestActivityTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default)
        => _activityService.GetLatestTimestampAsync(source, notAfter, cancellationToken);

    /// <inheritdoc />
    public Task<DateTime?> GetLatestStateSpanTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default)
        => _stateSpanService.GetLatestNonActivityTimestampAsync(source, notAfter, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTime>> GetOpenStateSpansAsync(
        string source,
        StateSpanCategory category,
        CancellationToken cancellationToken = default)
        => _stateSpanService.GetOpenFromSourceAsync(source, category, cancellationToken);

    /// <inheritdoc />
    public async Task<int> WithdrawStateSpansAsync(
        string source, StateSpanCategory category, IReadOnlySet<string> originalIds, CancellationToken cancellationToken = default)
    {
        var stored = await _stateSpanService.GetStateSpansKeyedAsync(originalIds, cancellationToken);
        return await DeletingAsync(WithdrawAsync);

        async Task<int> WithdrawAsync()
        {
            var withdrawn = 0;
            foreach (var span in stored.Where(span => span.Source == source))
                withdrawn += (await _stateSpanService.WithdrawStateSpanAsync(span.Id!, category, WriteOrigin.Live, cancellationToken)).Count;
            return withdrawn;
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedAsync(
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default)
        => _stateSpanService.GetStateSpansKeyedAsync(originalIds, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlySet<string>> GetTakenStateSpanKeysAsync(
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default)
        => _stateSpanService.GetTakenKeysAsync(originalIds, cancellationToken);
}
