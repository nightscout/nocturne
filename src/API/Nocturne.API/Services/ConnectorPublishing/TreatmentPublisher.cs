using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Foods;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.Uploads;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// Publishes treatment data received from connectors into both the legacy v1-v3 treatment store
/// (via <see cref="ITreatmentService"/>) and the v4 event-centric repositories for boluses, carb
/// intakes, BG checks, bolus calculations, and temporary basals.
/// </summary>
/// <seealso cref="ITreatmentPublisher"/>
internal sealed class TreatmentPublisher : ConnectorPublisherBase, ITreatmentPublisher
{
    private readonly ITreatmentService _treatmentService;
    private readonly LegacyTreatmentRepositories _repositories;
    private readonly IBasalInjectionRepository _basalInjectionRepository;
    private readonly IPatientInsulinRepository _patientInsulinRepository;
    private readonly IBasalRateResolver _basalRateResolver;
    private readonly ScheduleConvention _convention;
    private readonly IPatientDeviceStamper _patientDeviceStamper;
    private readonly MutationAuditHorizon _auditHorizon;
    private readonly TimeProvider _clock;
    private readonly ServedFoodNames? _foodNames;

    public TreatmentPublisher(
        ITreatmentService treatmentService,
        LegacyTreatmentRepositories repositories,
        IBasalInjectionRepository basalInjectionRepository,
        IPatientInsulinRepository patientInsulinRepository,
        IBasalRateResolver basalRateResolver,
        ScheduleConvention convention,
        IPatientDeviceStamper patientDeviceStamper,
        MutationAuditHorizon auditHorizon,
        IAuditContext auditContext,
        PublishSkipTally skips,
        ITenantAccessor tenantAccessor,
        IDocumentProcessingService processing,
        ILogger<TreatmentPublisher> logger,
        IRejectedUploadRecorder? rejected = null,
        TreatmentTelling? telling = null,
        TimeProvider? clock = null,
        ServedFoodNames? foodNames = null)
        : base(auditContext, skips, tenantAccessor, processing, logger, rejected, telling, treatmentService)
    {
        _clock = clock ?? TimeProvider.System;
        _foodNames = foodNames;
        _treatmentService = treatmentService ?? throw new ArgumentNullException(nameof(treatmentService));
        _repositories = repositories ?? throw new ArgumentNullException(nameof(repositories));
        _basalInjectionRepository = basalInjectionRepository ?? throw new ArgumentNullException(nameof(basalInjectionRepository));
        _patientInsulinRepository = patientInsulinRepository ?? throw new ArgumentNullException(nameof(patientInsulinRepository));
        _basalRateResolver = basalRateResolver ?? throw new ArgumentNullException(nameof(basalRateResolver));
        _convention = convention ?? throw new ArgumentNullException(nameof(convention));
        _patientDeviceStamper = patientDeviceStamper ?? throw new ArgumentNullException(nameof(patientDeviceStamper));
        _auditHorizon = auditHorizon ?? throw new ArgumentNullException(nameof(auditHorizon));
    }

    /// <remarks>
    /// Every row written carries the fingerprint of the treatment it came from
    /// (<see cref="UpstreamFingerprintScope"/>), which <see cref="PublishRecentTreatmentsAsync"/>
    /// compares against. The fingerprints are keyed by the id each treatment will be stored under
    /// (<see cref="ITreatmentService.ResolveStoredIdentitiesAsync"/>), and write-back echoes are
    /// dropped there, but named to the write (<see cref="LeftOutTreatments"/>). Rows stored under a
    /// treatment's client id are moved onto its id first
    /// (<see cref="ITreatmentService.RekeyClientIdRecordsAsync"/>), so the write lands on them.
    /// </remarks>
    public async Task<bool> PublishTreatmentsAsync(
        IEnumerable<Treatment> treatments,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var list = Disowned(treatments);
        try
        {
            IReadOnlySet<Treatment> echoes;
            using (PushSystemAudit())
                echoes = await _treatmentService.ResolveStoredIdentitiesAsync(list, cancellationToken);
            list.RemoveAll(echoes.Contains);

            var fingerprints = FingerprintsOf(list, source);

            using (PushSystemAudit())
                await _treatmentService.RekeyClientIdRecordsAsync(source, list, cancellationToken);

            using var scope = UpstreamFingerprintScope.Open(fingerprints);
            using var leftOut = LeftOutTreatments.Open(echoes, unchanged: [], unwritten: []);
            using var telling = TellAsASync();
            var written = await _treatmentService.CreateTreatmentsAsync(list, origin, cancellationToken);
            RecordSkippedDeleted(written.SkippedDeleted);
            RecordRefused(written.Rejected.Count);
            return true;
        }
        catch (TreatmentBatchFailedException failed)
        {
            RecordSkippedDeleted(failed.Written.SkippedDeleted);
            RecordRefused(failed.Written.Rejected.Count);
            Logger.LogError(failed, "Failed to publish treatments for {Source}", source);
            return false;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to publish treatments for {Source}", source);
            return false;
        }
        catch (RecordUnansweredException ex)
        {
            Logger.LogWarning(
                ex, "Did not write {Count} treatments of {Source}: the source did not say whether it still holds a record they would delete or overwrite",
                list.Count, source);
            return false;
        }
    }

    public Task<bool> PublishBolusesAsync(
        IEnumerable<Bolus> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => PublishAsync(
            records, _repositories.Boluses, source, origin, cancellationToken,
            beforeWrite: recordList => AttributeBolusesAsync(recordList, source, origin, cancellationToken));

    private async Task AttributeBolusesAsync(
        List<Bolus> records, string source, WriteOrigin origin, CancellationToken cancellationToken)
    {
        await ResolvePatientInsulinsAsync(records, InsulinRole.Bolus, origin, cancellationToken);
        await _patientDeviceStamper.StampAsync(records, DeviceAttributionCategories.Bolus, source, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<Bolus>> GetStoredBolusesAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        => _repositories.Boluses.GetLiveFromSourceAsync(source, from, to, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<CarbIntake>> GetStoredCarbIntakesAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        => _repositories.CarbIntakes.GetLiveFromSourceAsync(source, from, to, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<BasalInjection>> GetStoredBasalInjectionsAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        => _basalInjectionRepository.GetLiveFromSourceAsync(source, from, to, cancellationToken);

    /// <inheritdoc />
    public Task<int> ReplaceChangedBolusesAsync(
        IReadOnlyList<ChangedRecord<Bolus>> changes, string source, WriteOrigin origin,
        CancellationToken cancellationToken = default)
        => ReplaceChangedAsync(
            changes, _repositories.Boluses, source, origin,
            records => AttributeBolusesAsync(records, source, origin, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<int> ReplaceChangedCarbIntakesAsync(
        IReadOnlyList<ChangedRecord<CarbIntake>> changes, string source, WriteOrigin origin,
        CancellationToken cancellationToken = default)
        => ReplaceChangedAsync(
            changes, _repositories.CarbIntakes, source, origin, beforeWrite: null, cancellationToken);

    /// <inheritdoc />
    public Task<int> ReplaceChangedBasalInjectionsAsync(
        IReadOnlyList<ChangedRecord<BasalInjection>> changes, string source, WriteOrigin origin,
        CancellationToken cancellationToken = default)
        => ReplaceChangedAsync(
            changes, _basalInjectionRepository, source, origin,
            records => AttributeBasalInjectionsAsync(records, source, origin, cancellationToken), cancellationToken);

    /// <remarks>Prepares the records as <see cref="ConnectorPublisherBase.PublishAsync{TRecord}"/> does.</remarks>
    private async Task<int> ReplaceChangedAsync<TRecord, TRepository>(
        IReadOnlyList<ChangedRecord<TRecord>> changes, TRepository repository, string source,
        WriteOrigin origin, Func<List<TRecord>, Task>? beforeWrite, CancellationToken cancellationToken)
        where TRecord : class, IV4Record
        where TRepository : ISyncKeyedRepository<TRecord>, ILegacyKeyedRepository<TRecord>
    {
        if (changes.Count == 0)
            return 0;

        Purify(changes.Select(change => change.Record));
        changes = await WithoutRefusedAsync(
            changes, change => UnstorableText.ReasonFor(change.Record),
            refused => UnstorableText.Of(new BulkWriteRejection<TRecord>(refused.Index, refused.Record.Record, refused.Reason), source));
        if (changes.Count == 0)
            return 0;

        using (PushSystemAudit())
        {
            if (beforeWrite is not null)
                await beforeWrite([.. changes.Select(change => change.Record)]);
            var changed = await _treatmentService.ChangingByConnectorAsync(
                StoredAsync, () => repository.ReplaceChangedAsync(source, changes, origin, cancellationToken));
            return changed.Count;
        }

        async Task<IReadOnlyCollection<Guid>> StoredAsync()
        {
            string[] keys = [.. changes.SelectMany(change => change.StoredKeys).Distinct(StringComparer.Ordinal)];
            return
            [
                .. (await repository.GetLiveBySyncIdentifierAsync(source, keys, cancellationToken))
                    .Concat((await repository.GetByLegacyIdsAsync(keys, cancellationToken)).Where(row => row.DataSource == source))
                    .Select(row => row.Id).Distinct(),
            ];
        }
    }

    private async Task<int> DeleteUnchangedAsync<TRecord>(
        IReadOnlyList<TRecord> rows, Func<TRecord, Task<bool>> delete)
        where TRecord : class, IV4Record
    {
        var deleted = 0;
        foreach (var row in rows)
        {
            if (await DeletingAsync(() => delete(row)))
                deleted++;
        }

        return deleted;
    }

    /// <inheritdoc />
    public Task<int> WithdrawTreatmentsAsync(
        SyncDataType type, string source, IReadOnlySet<string> keys, CancellationToken cancellationToken = default)
        => type switch
        {
            SyncDataType.Boluses => WithdrawAsync(_repositories.Boluses, source, keys, cancellationToken),
            SyncDataType.CarbIntake => WithdrawAsync(_repositories.CarbIntakes, source, keys, cancellationToken),
            SyncDataType.BasalInjections => WithdrawAsync(_basalInjectionRepository, source, keys, cancellationToken),
            SyncDataType.ManualBG => WithdrawAsync(_repositories.BGChecks, source, keys, cancellationToken),
            SyncDataType.Notes => WithdrawAsync(_repositories.Notes, source, keys, cancellationToken),
            SyncDataType.DeviceEvents => WithdrawAsync(_repositories.DeviceEvents, source, keys, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Not a treatment that a source withdraws."),
        };

    private async Task<int> WithdrawAsync<TRecord>(
        ISyncKeyedRepository<TRecord> repository, string source, IReadOnlySet<string> keys, CancellationToken cancellationToken)
        where TRecord : class, IV4Record
    {
        var auditedSince = await _auditHorizon.CompleteSinceAsync(cancellationToken);
        return await InPartsAsync(keys, async part =>
        {
            var deleted = await DeletingAsync(
                () => repository.WithdrawUneditedAsync(source, part, auditedSince, WriteOrigin.Live, cancellationToken));
            if (deleted.OfType<DeviceEvent>().Select(deviceEvent => deviceEvent.Id).ToList() is { Count: > 0 } events)
                await _treatmentService.SettleWithdrawnPumpEventsAsync(events, auditedSince);
            return deleted.Count;
        });
    }

    /// <inheritdoc />
    public Task<int> DeleteUnchangedBolusesAsync(
        IReadOnlyList<Bolus> rows, string source, CancellationToken cancellationToken = default)
        => DeleteUnchangedAsync(
            rows, row => _repositories.Boluses.DeleteUnchangedAsync(source, row, WriteOrigin.Live, cancellationToken));

    /// <inheritdoc />
    public Task<int> DeleteUnchangedCarbIntakesAsync(
        IReadOnlyList<CarbIntake> rows, string source, CancellationToken cancellationToken = default)
        => DeleteUnchangedAsync(
            rows, row => _repositories.CarbIntakes.DeleteUnchangedAsync(source, row, WriteOrigin.Live, cancellationToken));

    public Task<bool> PublishCarbIntakesAsync(
        IEnumerable<CarbIntake> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => PublishAsync(records, _repositories.CarbIntakes, source, origin, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> PublishMealCarbsAsync(
        IEnumerable<CarbIntake> records,
        IReadOnlyList<MealEntry> entries,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var list = records.ToList();
        if (entries.Count == 0)
            return await PublishCarbIntakesAsync(list, source, origin, cancellationToken);

        try
        {
            // Before the meals are settled: carbs that are not stored must not take the place of others.
            list = await WithoutUnstorableAsync(list, source);
            var ids = entries.SelectMany(entry => entry.Boluses.Select(bolus => bolus.LegacyId).Append(entry.LegacyId))
                .ToHashSet(StringComparer.Ordinal);
            var stored = await StoredRedate.ReadAsync(_repositories.CarbIntakes, ids, source, cancellationToken);
            var settled = MealCarbs.Settle(
                list,
                entries,
                stored.ToDictionary(row => row.Key, row => Held(row.Value)),
                await DeletedByPersonAsync(ids, list, source, cancellationToken),
                await _repositories.CarbIntakes.GetDeletedLegacyIdsAsync(ids, cancellationToken));

            if (!await PublishCarbIntakesAsync(settled.Write, source, origin, cancellationToken))
                return false;

            await InPartsAsync(settled.Delete, ids => ReplaceAsync(ids, settled.Successors, source, origin, cancellationToken));
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, list, source);
            return false;
        }
    }

    /// <summary>
    /// Deletes the carbs <paramref name="ids"/> name, and gives the foods of each to the one of
    /// <paramref name="successors"/> that takes its place. One that a person changed stays, and so does one whose successor
    /// is not stored.
    /// </summary>
    private async Task<int> ReplaceAsync(
        IReadOnlySet<string> ids, IReadOnlyDictionary<string, string> successors, string source, WriteOrigin origin, CancellationToken ct)
    {
        List<string> named = [.. ids, .. ids.Where(successors.ContainsKey).Select(id => successors[id])];
        Task<Dictionary<string, CarbIntake>> ReadAsync() => StoredRedate.ReadAsync(_repositories.CarbIntakes, named, source, ct);
        var stored = await ReadAsync();
        using (PushSystemAudit())
            return await (_foodNames?.AnnouncingHandOverAsync(
                [.. stored.Where(row => ids.Contains(row.Key)).Select(row => row.Value)],
                [.. stored.Where(row => !ids.Contains(row.Key)).Select(row => row.Value)], WriteAsync, ct) ?? WriteAsync());

        async Task<int> WriteAsync()
        {
            // Read again, for what a person changed while this waited to tell of it.
            var held = await ReadAsync();
            var surplus = ids
                .Where(id => held.TryGetValue(id, out var row) && !Held(row).Edited
                    && (!successors.TryGetValue(id, out var successor) || held.ContainsKey(successor)))
                .ToHashSet(StringComparer.Ordinal);
            if (surplus.Count == 0)
                return 0;

            foreach (var id in surplus.Where(successors.ContainsKey))
                await _repositories.CarbIntakes.HandOverFoodsAsync(held[id].Id, held[successors[id]].Id, ct: ct);
            return await DeletingAsync(() => _repositories.CarbIntakes.DeleteFromSourceAsync(source, surplus, origin, ct));
        }
    }

    /// <inheritdoc />
    public async Task<int> ReturnFoodsAsync(string source, bool complete, CancellationToken cancellationToken = default)
    {
        using var audit = PushSystemAudit();
        var given = await _repositories.CarbIntakes.FindFoodHandOversAsync(source, cancellationToken);
        if (given.Count > 0)
            await (_foodNames?.AnnouncingHandOverAsync(
                [.. given.Select(foods => foods.From)], [.. given.Select(foods => foods.To)], WriteAsync, cancellationToken) ?? WriteAsync());
        if (complete)
            await _repositories.CarbIntakes.ReleaseFoodsOfDeletedAsync(source, cancellationToken);
        return given.Count;

        async Task<int> WriteAsync()
        {
            foreach (var foods in given)
                await _repositories.CarbIntakes.HandOverFoodsAsync(foods.From.Id, foods.To.Id, foods.Foods, cancellationToken);
            return given.Count;
        }
    }

    private static HeldCarbs Held(CarbIntake row) => new(row.Carbs, row.EditedFields is { Length: > 0 });

    /// <summary>
    /// The carbs a person deleted from <paramref name="ids"/>. The amount is read around the times of
    /// <paramref name="records"/>, and is unknown for a record that lay further away.
    /// </summary>
    private async Task<Dictionary<string, HeldCarbs>> DeletedByPersonAsync(
        IReadOnlyCollection<string> ids, List<CarbIntake> records, string source, CancellationToken ct)
    {
        var deleted = (await _repositories.CarbIntakes.GetHeldLegacyIdsAsync(ids, ct)).DeletedByUser
            .ToDictionary(id => id, _ => new HeldCarbs(null, false), StringComparer.Ordinal);
        if (deleted.Count == 0 || records.Count == 0)
            return deleted;

        var margin = TimeSpan.FromHours(1);
        var rows = await _repositories.CarbIntakes.GetIncludingDeletedAsync(
            records.Min(record => record.Timestamp) - margin, records.Max(record => record.Timestamp) + margin,
            source, int.MaxValue, descending: false, ct);
        foreach (var row in rows.Where(row => row is { Deleted: true, Record.LegacyId: { } id } && deleted.ContainsKey(id)))
            deleted[row.Record.LegacyId!] = Held(row.Record);
        return deleted;
    }

    public Task<bool> PublishBGChecksAsync(
        IEnumerable<BGCheck> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => PublishAsync(records, _repositories.BGChecks, source, origin, cancellationToken);

    public Task<bool> PublishBolusCalculationsAsync(
        IEnumerable<BolusCalculation> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => PublishAsync(records, _repositories.BolusCalculations, source, origin, cancellationToken);

    public async Task<bool> PublishTempBasalsAsync(
        IEnumerable<TempBasal> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default,
        IReadOnlySet<string>? kept = null,
        bool reconcile = true,
        Func<string, SourcePosition?>? positionOf = null,
        bool scheduleAsRead = false)
    {
        var sent = records.ToList();
        var storable = await WithoutUnstorableAsync(sent, source);
        List<TempBasal> refused = [.. sent.Except(storable, ReferenceEqualityComparer.Instance).Cast<TempBasal>()];
        return await PublishAsync(
            storable, _repositories.TempBasals, source, origin, cancellationToken,
            beforeWrite: async recordList =>
            {
                if (scheduleAsRead)
                    await ForgetUnknownSchedulesAsync(recordList, source, cancellationToken);
                // Another server's record may come from before it had a schedule.
                await new RelativeTempBasalRates(_basalRateResolver, _convention).ResolveAsync(
                    recordList.Where(t => t is { ExtendedBolusRate: not null, ScheduledRate: null }), cancellationToken);
                await ReconcileTempBasalWindowAsync(recordList, refused, source, kept, reconcile, positionOf, origin, cancellationToken);
            });
    }

    /// <summary>
    /// Takes the rate and the scheduled rate off each of <paramref name="records"/> whose schedule is not known, by the
    /// rule of <c>scheduleAsRead</c> on <see cref="ITreatmentPublisher.PublishTempBasalsAsync"/>.
    /// </summary>
    private async Task ForgetUnknownSchedulesAsync(
        List<TempBasal> records, string source, CancellationToken cancellationToken)
    {
        var scheduled = records
            .Where(record => record is { Origin: not TempBasalOrigin.Suspended, ScheduledRate: not null })
            .ToList();
        if (scheduled.Count == 0)
            return;

        var newest = scheduled.Max(record => record.StartTimestamp);

        var stored = await StoredRedate.ReadAsync(
            _repositories.TempBasals, StoredRedate.ByLegacyId(scheduled).Keys, source, cancellationToken);
        var readsTheSameAround = ScheduleAround(stored.Values);
        foreach (var record in scheduled.Where(record => record.StartTimestamp < newest && !readsTheSameAround(record)))
        {
            record.Rate = null;
            record.ScheduledRate = null;
        }
    }

    /// <summary>
    /// Tells whether a record's scheduled rate is also that of the last row of <paramref name="stored"/> before it with
    /// a known one, and of the first after it, if any: the rule of
    /// <see cref="ITreatmentPublisher.CompleteTempBasalsAsync"/>.
    /// </summary>
    private static Func<TempBasal, bool> ScheduleAround(IEnumerable<TempBasal> stored)
    {
        List<(DateTime Start, double Scheduled)> known =
        [
            .. stored
                .Where(row => row.ScheduledRate is not null)
                .Select(row => (Start: row.StartTimestamp, Scheduled: row.ScheduledRate!.Value))
                .OrderBy(row => row.Start),
        ];

        return record =>
        {
            var after = known.FindIndex(row => row.Start > record.StartTimestamp);
            var before = known.FindLastIndex(row => row.Start < record.StartTimestamp);
            return before >= 0
                && known[before].Scheduled == record.ScheduledRate
                && (after < 0 || known[after].Scheduled == record.ScheduledRate);
        };
    }

    public async Task<bool> CompleteTempBasalsAsync(
        IEnumerable<TempBasal> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default,
        DateTime? resumedAt = null)
    {
        var read = records.ToList();
        var ends = StoredRedate.ByLegacyId(
            read.Where(record => record is { Origin: TempBasalOrigin.Suspended, EndTimestamp: not null }));
        var rates = StoredRedate.ByLegacyId(
            read.Where(record => record is { Origin: not TempBasalOrigin.Suspended, Rate: not null, ScheduledRate: not null }));
        if (ends.Count == 0 && rates.Count == 0 && resumedAt is null)
            return true;

        List<TempBasal> completed = [];
        try
        {
            var stored = await StoredRedate.ReadAsync(
                _repositories.TempBasals, rates.Keys.Concat(ends.Keys), source, cancellationToken);
            completed =
            [
                .. WithRatesFilled(stored.Where(pair => !ends.ContainsKey(pair.Key)), rates),
                .. WithEndsFilled(stored, ends),
            ];
            if (resumedAt is { } resumed && await ResumedAsync(read, stored.Values, source, resumed, cancellationToken) is { } suspension)
                completed.Add(suspension);
            if (completed.Count == 0)
                return true;

            using (PushSystemAudit())
            {
                var written = (await SendingChangedAsync(
                    () => _repositories.TempBasals.CompleteAsync(completed, origin, cancellationToken))).Count;
                if (written > 0)
                {
                    Logger.LogInformation(
                        "Gave {Count} stored temp basals of {Source} the rate or end they were stored without", written, source);
                }
            }

            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, completed, source);
            return false;
        }
    }

    /// <summary>
    /// The rows of <paramref name="stored"/> whose unknown rate <paramref name="reported"/> gives, with it set, by the
    /// rule of <see cref="ITreatmentPublisher.CompleteTempBasalsAsync"/>.
    /// </summary>
    private static List<TempBasal> WithRatesFilled(
        IEnumerable<KeyValuePair<string, TempBasal>> stored, Dictionary<string, TempBasal> reported)
    {
        var rows = stored.ToList();
        var readsTheSameAround = ScheduleAround(rows.Select(pair => pair.Value));
        List<TempBasal> filled = [];
        foreach (var (legacyId, row) in rows)
        {
            if (row is not { Rate: null, ScheduledRate: null, Percent: null, Origin: not TempBasalOrigin.Suspended }
                || !reported.TryGetValue(legacyId, out var record)
                || !readsTheSameAround(record))
                continue;

            row.Rate = record.Rate;
            row.ScheduledRate = record.ScheduledRate;
            filled.Add(row);
        }

        return filled;
    }

    /// <summary>The open suspensions of <paramref name="stored"/> that <paramref name="ends"/> closes, with the end set.</summary>
    private static List<TempBasal> WithEndsFilled(
        Dictionary<string, TempBasal> stored, Dictionary<string, TempBasal> ends)
    {
        List<TempBasal> filled = [];
        foreach (var (legacyId, row) in stored)
        {
            if (row is not { Origin: TempBasalOrigin.Suspended, EndTimestamp: null }
                || !ends.TryGetValue(legacyId, out var record)
                || record.EndTimestamp < row.StartTimestamp)
                continue;

            row.EndTimestamp = record.EndTimestamp;
            filled.Add(row);
        }

        return filled;
    }

    /// <summary>
    /// The stored suspension that <paramref name="resumedAt"/> ends, with the end set, or null, by the rule of
    /// <see cref="ITreatmentPublisher.CompleteTempBasalsAsync"/>.
    /// </summary>
    private async Task<TempBasal?> ResumedAsync(
        List<TempBasal> read, IReadOnlyCollection<TempBasal> stored, string source, DateTime resumedAt,
        CancellationToken cancellationToken)
    {
        var readsTheSameAround = ScheduleAround(stored);
        var newest = await _repositories.TempBasals.GetNewestFromSourceAsync(
            source, resumedAt - TempBasal.MaxDuration, cancellationToken);
        if (newest is not { Origin: TempBasalOrigin.Suspended, EndTimestamp: null }
            || newest.StartTimestamp >= resumedAt
            || read.Any(record => record.LegacyId == newest.LegacyId || DeliversBetween(record, newest.StartTimestamp)))
            return null;

        // The interval the pump resumed in starts before the Resume and can have a rate.
        bool DeliversBetween(TempBasal record, DateTime suspendedAt) =>
            record.Origin != TempBasalOrigin.Suspended
            && record.StartTimestamp > suspendedAt && record.EndTimestamp <= resumedAt
            && (record.Rate != 0 || !readsTheSameAround(record));

        newest.EndTimestamp = resumedAt;
        return newest;
    }

    /// <inheritdoc />
    public async Task<int> CorrectTempBasalsAsync(
        IEnumerable<TempBasal> records, string source, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var sent = records.Where(record => record.LegacyId is not null)
            .ToLookup(record => record.LegacyId!, StringComparer.Ordinal);
        var stored = await StoredRedate.ReadAsync(
            _repositories.TempBasals, sent.Select(same => same.Key), source, cancellationToken);
        List<TempBasal> corrected = [];
        List<TempBasal> newRates = [];
        foreach (var (legacyId, row) in stored)
        {
            if (ChangeOf(row, [.. sent[legacyId]]) is not { } record)
                continue;

            if (record.Rate is { } rate && !KeepsRate(row, record))
            {
                (row.Rate, row.Origin, row.OriginEvidence) = (rate, record.Origin, record.OriginEvidence);
                newRates.Add(row);
            }

            if (LengthOf(record) is { } length && !KeepsLength(row, record))
                row.EndTimestamp = row.StartTimestamp + length;
            corrected.Add(row);
        }

        if (corrected.Count == 0)
            return 0;

        IReadOnlyList<TempBasal> written;
        using (PushSystemAudit())
        {
            await ReportedTempBasals.SettleAsync(_basalRateResolver, newRates, cancellationToken);
            written = await WriteAsync();
        }

        Logger.LogInformation(
            "Gave {Count} stored temp basals of {Source} the rate or length the source now sends", written.Count, source);
        return written.Count;

        async Task<IReadOnlyList<TempBasal>> WriteAsync()
        {
            List<TempBasal> updated = [];
            foreach (var rows in corrected.Chunk(StoredRedate.WriteChunk))
            {
                // An upsert would insert a row deleted since it was read.
                var live = await StoredRedate.ReadAsync(
                    _repositories.TempBasals, rows.Select(row => row.LegacyId!), source, cancellationToken);
                updated.AddRange((await SendingChangedAsync(() => _repositories.TempBasals.BulkUpsertAsync(
                    rows.Where(row => live.ContainsKey(row.LegacyId!)), origin, cancellationToken))).Updated);
            }

            return updated;
        }
    }

    /// <summary>
    /// The one of <paramref name="records"/> that <paramref name="row"/> follows, or null when it stays as it is, by the
    /// rule of <see cref="ITreatmentPublisher.CorrectTempBasalsAsync"/>.
    /// </summary>
    private static TempBasal? ChangeOf(TempBasal row, List<TempBasal> records)
    {
        var withLength = records.Where(record => LengthOf(record) is not null).ToList();
        if (withLength.Count > 0)
            records = withLength;
        else if (LengthOf(row) is not null)
            return null;

        return records.Exists(record => KeepsRate(row, record) && KeepsLength(row, record)) ? null : records[0];
    }

    private static bool KeepsRate(IPersonEditable row, TempBasal record) =>
        record.Rate is null || record.Rate == ((TempBasal)row).Rate || row.HoldsEdit(nameof(TempBasal.Rate));

    private static bool KeepsLength(IPersonEditable row, TempBasal record) =>
        LengthOf(record) is null || LengthOf(record) == LengthOf((TempBasal)row)
        || row.HoldsEdit(nameof(TempBasal.EndTimestamp));

    private static TimeSpan? LengthOf(TempBasal span) => span.EndTimestamp - span.StartTimestamp;

    public Task<bool> RedateTempBasalsAsync(
        IEnumerable<TempBasal> records, string source, CancellationToken cancellationToken = default,
        IReadOnlySet<string>? keepLengthOf = null, IReadOnlyDictionary<string, DateTime>? movesFrom = null)
        => RedateAsync(
            records, _repositories.TempBasals, source,
            (stored, span) => movesFrom is null
                ? StoredRedate.Span(stored, span, keepLength: span.LegacyId is { } id && keepLengthOf?.Contains(id) == true)
                : movesFrom.TryGetValue(span.LegacyId!, out var from) && StoredRedate.SpanFrom(stored, span, from),
            cancellationToken,
            beforeWrite: (rows, token) => ReportedTempBasals.SettleAsync(_basalRateResolver, rows, token));

    public Task<bool> RedateBolusCalculationsAsync(
        IEnumerable<BolusCalculation> records, string source, CancellationToken cancellationToken = default)
        => RedateAsync(records, _repositories.BolusCalculations, source, StoredRedate.Record, cancellationToken);

    public Task<bool> RedateBolusesAsync(
        IEnumerable<Bolus> records, string source, CancellationToken cancellationToken = default)
        => RedateAsync(
            records, _repositories.Boluses, source, StoredRedate.Record, cancellationToken, keyed: _repositories.Boluses);

    public Task<bool> RedateCarbIntakesAsync(
        IEnumerable<CarbIntake> records, string source, CancellationToken cancellationToken = default)
        => RedateAsync(
            records, _repositories.CarbIntakes, source, StoredRedate.Record, cancellationToken, keyed: _repositories.CarbIntakes);

    public Task<bool> RedateBasalInjectionsAsync(
        IEnumerable<BasalInjection> records, string source, CancellationToken cancellationToken = default)
        => RedateAsync(
            records, _basalInjectionRepository, source, StoredRedate.Record, cancellationToken, keyed: _basalInjectionRepository);

    public Task<bool> RedateBGChecksAsync(
        IEnumerable<BGCheck> records, string source, CancellationToken cancellationToken = default)
        => RedateAsync(records, _repositories.BGChecks, source, StoredRedate.Record, cancellationToken);

    /// <summary>
    /// Attributes the incoming temp basals and reconciles the source's window against them:
    /// soft-delete only the rows this source no longer reports, leaving still-reported rows active
    /// so <c>BulkCreateAsync</c> (which skips already-active legacy ids) makes an unchanged resync a
    /// no-op rather than a delete-the-window-then-reinsert sweep. With <paramref name="positionOf"/> a row
    /// from outside what the batch read (<see cref="SourceReadRange"/>) is left active too, and so is one in the time of
    /// a record of <paramref name="refused"/>: nothing takes its place, and its delivery would be missing.
    /// </summary>
    private async Task ReconcileTempBasalWindowAsync(
        List<TempBasal> recordList, List<TempBasal> refused, string source, IReadOnlySet<string>? kept, bool reconcile,
        Func<string, SourcePosition?>? positionOf, WriteOrigin origin, CancellationToken cancellationToken)
    {
        await _patientDeviceStamper.StampAsync(
            recordList, DeviceAttributionCategories.TempBasal, source, cancellationToken);

        if (reconcile)
        {
            var incomingLegacyIds = recordList
                .Select(r => r.LegacyId)
                .Where(id => !string.IsNullOrEmpty(id))
                .Select(id => id!)
                .ToHashSet();
            var read = positionOf is null ? null : new SourceReadRange(incomingLegacyIds, positionOf);
            if (kept is not null)
                incomingLegacyIds.UnionWith(kept);

            var from = recordList.Min(r => r.StartTimestamp);
            var to = recordList.Max(r => r.StartTimestamp);
            if (read is not null || refused.Count > 0)
            {
                var absent = await _repositories.TempBasals.GetAbsentLegacyIdsAsync(
                    source, from, to, incomingLegacyIds, cancellationToken);
                if (read is not null)
                    incomingLegacyIds.UnionWith(absent.Where(read.LeftOut));
                if (refused.Count > 0)
                {
                    var stored = await StoredRedate.ReadAsync(_repositories.TempBasals, absent, source, cancellationToken);
                    incomingLegacyIds.UnionWith(stored
                        .Where(row => refused.Exists(record => record.LegacyId == row.Key || Overlap(record, row.Value)))
                        .Select(row => row.Key));
                }
            }

            await DeletingAsync(() => _repositories.TempBasals.SoftDeleteAbsentBySourceAndDateRangeAsync(
                source, from, to, incomingLegacyIds, _clock.GetUtcNow().UtcDateTime - CurrentTreatments.Window, origin, cancellationToken));
        }

        var reclassifiedCount = await ReportedTempBasals.SettleAsync(_basalRateResolver, recordList, cancellationToken);
        if (reclassifiedCount > 0)
            Logger.LogInformation(
                "Reclassified {Count}/{Total} TempBasal records from Scheduled to Algorithm "
                + "(rate differs from programmed basal schedule) for {Source}",
                reclassifiedCount, recordList.Count, source);
    }

    private static bool Overlap(TempBasal one, TempBasal other) =>
        one.StartTimestamp == other.StartTimestamp
        || (one.StartTimestamp < (other.EndTimestamp ?? other.StartTimestamp)
            && other.StartTimestamp < (one.EndTimestamp ?? one.StartTimestamp));

    public Task<bool> PublishBasalInjectionsAsync(
        IEnumerable<BasalInjection> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
        => PublishAsync(
            records, _basalInjectionRepository, source, origin, cancellationToken,
            beforeWrite: recordList => AttributeBasalInjectionsAsync(recordList, source, origin, cancellationToken));

    private async Task AttributeBasalInjectionsAsync(
        List<BasalInjection> records, string source, WriteOrigin origin, CancellationToken cancellationToken)
    {
        await ResolvePatientInsulinsAsync(records, InsulinRole.Basal, origin, cancellationToken);
        await _patientDeviceStamper.StampAsync(records, DeviceAttributionCategories.BasalInjection, source, cancellationToken);
    }

    /// <inheritdoc cref="ConnectorPublisherBase.LatestTimestampAsync" />
    /// <remarks>The v1 <c>treatments</c> collection spans every decomposed treatment type.</remarks>
    public Task<DateTime?> GetLatestTreatmentTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default)
        => LatestTimestampAsync(
            () => _repositories.Boluses.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            () => _repositories.CarbIntakes.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            () => _repositories.BGChecks.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            () => _repositories.BolusCalculations.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            () => _repositories.TempBasals.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            () => _basalInjectionRepository.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            () => _repositories.Notes.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            () => _repositories.DeviceEvents.GetLatestTimestampAsync(source, notAfter, cancellationToken));

    /// <inheritdoc />
    public Task<DateTime?> GetLatestTreatmentTimestampAsync(
        SyncDataType type,
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default)
        => type switch
        {
            SyncDataType.Boluses => _repositories.Boluses.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            SyncDataType.CarbIntake => _repositories.CarbIntakes.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            SyncDataType.ManualBG or SyncDataType.BGChecks =>
                _repositories.BGChecks.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            SyncDataType.BolusCalculations =>
                _repositories.BolusCalculations.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            SyncDataType.TempBasals => _repositories.TempBasals.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            SyncDataType.BasalInjections =>
                _basalInjectionRepository.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            SyncDataType.Notes => _repositories.Notes.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            SyncDataType.DeviceEvents => _repositories.DeviceEvents.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Not a treatment type."),
        };

    /// <inheritdoc />
    public async Task<DateTime?> GetMovedTreatmentPointAsync(
        SyncDataType? type, string source, CancellationToken cancellationToken = default)
    {
        IPersonEditedRepository[] repositories = type switch
        {
            null =>
            [
                _repositories.Boluses, _repositories.CarbIntakes, _repositories.BGChecks, _repositories.DeviceEvents,
                _repositories.TempBasals, _basalInjectionRepository, _repositories.Notes, _repositories.BolusCalculations,
            ],
            SyncDataType.Boluses => [_repositories.Boluses],
            SyncDataType.CarbIntake => [_repositories.CarbIntakes],
            SyncDataType.ManualBG or SyncDataType.BGChecks => [_repositories.BGChecks],
            SyncDataType.DeviceEvents => [_repositories.DeviceEvents],
            SyncDataType.Notes => [_repositories.Notes],
            SyncDataType.BolusCalculations => [_repositories.BolusCalculations],
            SyncDataType.TempBasals => [_repositories.TempBasals],
            SyncDataType.BasalInjections => [_basalInjectionRepository],
            _ => [],
        };

        DateTime? earliest = null;
        foreach (var repository in repositories)
        {
            if (await repository.GetMovedResumePointAsync(source, cancellationToken) is { } point
                && (earliest is null || point < earliest))
                earliest = point;
        }

        return earliest;
    }

    /// <summary>
    /// The treatments with their durations taken as Nocturne's own (<see cref="Treatment.DisownDuration"/>):
    /// a connector copies another server's record, so it serves whole, adding no fraction to what AAPS reads.
    /// </summary>
    private static List<Treatment> Disowned(IEnumerable<Treatment> treatments)
    {
        var list = treatments.ToList();
        foreach (var treatment in list)
            treatment.DisownDuration();
        return list;
    }

    private static Dictionary<(string? Source, string LegacyId), string?> FingerprintsOf(
        IEnumerable<Treatment> treatments, string source)
        => FingerprintsOf(treatments, source, t => t.DataSource, TreatmentDecomposer.UpstreamFingerprint);

    /// <inheritdoc />
    /// <remarks>
    /// The conflict rule is <see cref="TreatmentDecomposer.SelectForRepublishAsync"/>'s. The echoes are published with
    /// what is decomposed again, which drops them, but first gives a record with no legacy id the id its echo names.
    /// </remarks>
    public async Task<int?> PublishRecentTreatmentsAsync(
        IEnumerable<Treatment> treatments,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        TreatmentRepublish selected;
        try
        {
            using (PushSystemAudit())
                selected = await _treatmentService.SelectForRepublishAsync(source, Disowned(treatments), cancellationToken);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to compare recent treatments with what is stored for {Source}", source);
            return null;
        }
        catch (RecordUnansweredException ex)
        {
            Logger.LogWarning(
                ex, "Did not compare recent treatments of {Source}: the source did not say whether it holds a newer copy of one", source);
            return null;
        }

        if (selected.Count == 0)
            return 0;

        var spansWritten = await RepublishSpansAsync(selected.Spans, source, origin, cancellationToken);
        using var leftOut = LeftOutTreatments.Open(echoes: [], selected.Unchanged, selected.Unwritten);
        var decomposed = selected.Decompose.Count == 0
                         || await PublishTreatmentsAsync(
                             [.. selected.Decompose, .. selected.Echoes], source, origin, cancellationToken);
        return spansWritten && decomposed ? selected.Count : null;
    }

    /// <summary>
    /// <see cref="ITreatmentService.RepublishSpansAsync"/>, each span stamped with the fingerprint of the
    /// treatment it is written from.
    /// </summary>
    /// <returns>Whether the write succeeded.</returns>
    private async Task<bool> RepublishSpansAsync(
        IReadOnlyList<Treatment> treatments, string source, WriteOrigin origin, CancellationToken cancellationToken)
    {
        if (treatments.Count == 0)
            return true;

        try
        {
            using (PushSystemAudit())
            using (UpstreamFingerprintScope.Open(FingerprintsOf(treatments, source)))
                await _treatmentService.RepublishSpansAsync(source, treatments, origin, cancellationToken);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogError(ex, "Failed to write the changed overrides and temporary targets of {Source}", source);
            return false;
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTime>> GetStoredTreatmentIdsAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        => _treatmentService.GetStoredIdsFromSourceAsync(source, from, to, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<Treatment, StoredTreatmentKey>> GetKeptDosesAsync(
        string source, IReadOnlyCollection<Treatment> treatments, CancellationToken cancellationToken = default)
        => _treatmentService.GetKeptDosesAsync(source, treatments, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredTreatmentKey>> GetOpenSpanTreatmentsAsync(
        string source, StoredTreatmentKey? after, int limit, CancellationToken cancellationToken = default)
        => _treatmentService.GetOpenSpansFromSourceAsync(source, after, limit, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredTreatmentKey>> GetClosedSpanTreatmentsAsync(
        string source, DateTime from, DateTime before, StoredTreatmentKey? after, int limit,
        CancellationToken cancellationToken = default)
        => _treatmentService.GetClosedSpansFromSourceAsync(source, from, before, after, limit, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, CarbIntake>> GetStoredCarbIntakesAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
    {
        var stored = await _repositories.CarbIntakes.GetByLegacyIdsAsync(legacyIds, cancellationToken);
        return stored.ToDictionary(c => c.LegacyId!, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DeletedCarbs>> GetDeletedCarbIntakesAsync(
        string source, DateTime from, DateTime to, TimeSpan sameMeal, CancellationToken cancellationToken = default)
        => _repositories.CarbIntakes.GetDeletedByPersonAsync(source, from, to, sameMeal, cancellationToken);

    /// <inheritdoc />
    public Task<HeldLegacyIds> GetHeldCarbIntakeIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        => _repositories.CarbIntakes.GetHeldLegacyIdsAsync(legacyIds, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, Bolus>> GetStoredBolusesAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        => await StoredRedate.ReadAsync(_repositories.Boluses, legacyIds, source, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, BasalInjection>> GetStoredBasalInjectionsAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        => await StoredRedate.ReadAsync(_basalInjectionRepository, legacyIds, source, cancellationToken);

    /// <inheritdoc />
    public async Task<int> DeleteTreatmentsAsync(
        string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default)
    {
        using (PushSystemAudit())
            return await InPartsAsync(legacyIds, ids => _treatmentService.DeleteFromSourceAsync(source, ids, cancellationToken));
    }

    /// <inheritdoc />
    public Task<int> DeleteTempBasalsAsync(
        string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default)
        => InPartsAsync(legacyIds, ids => DeletingAsync(
            () => _repositories.TempBasals.DeleteFromSourceAsync(source, ids, WriteOrigin.Live, cancellationToken)));

    /// <inheritdoc />
    public Task<int> DeleteBolusesAsync(
        string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default)
        => InPartsAsync(legacyIds, ids => DeletingAsync(async () =>
            await _repositories.Boluses.DeleteFromSourceAsync(source, ids, WriteOrigin.Live, cancellationToken)
            + await _repositories.BolusCalculations.DeleteFromSourceAsync(source, ids, WriteOrigin.Live, cancellationToken)));

    /// <inheritdoc />
    public async Task<MirroredRows?> MirrorPatientInsulinsAsync(
        IReadOnlyList<PatientInsulin> insulins,
        IReadOnlyCollection<Guid> copiedBefore,
        string source,
        CancellationToken cancellationToken = default)
    {
        try
        {
            Purify(insulins);
            using (PushSystemAudit())
            {
                var (rows, skippedDeleted) = await _patientInsulinRepository.MirrorAsync(insulins, copiedBefore, cancellationToken);
                RecordSkippedDeleted(skippedDeleted);
                return rows;
            }
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            LogPublishFailure(ex, insulins, source);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> HasPatientInsulinsAsync(CancellationToken cancellationToken = default) =>
        (await _patientInsulinRepository.GetAllAsync(cancellationToken)).Any();

    // ── Patient Insulin resolution helpers ──────────────────────────────

    /// <summary>
    /// For records that carry a <see cref="TreatmentInsulinContext"/> with a placeholder
    /// <c>PatientInsulinId</c> (Guid.Empty), resolves or auto-creates the corresponding
    /// <see cref="PatientInsulin"/> record and updates the context in place. A null context is the
    /// uploader shape (no insulin catalog knowledge) and stays null.
    /// </summary>
    private async Task ResolvePatientInsulinsAsync<TRecord>(
        List<TRecord> records, InsulinRole role, WriteOrigin origin, CancellationToken ct)
        where TRecord : IInsulinContextHolder
    {
        var needsResolution = records
            .Where(r => r.InsulinContext is { PatientInsulinId: var id } && id == Guid.Empty)
            .ToList();

        if (needsResolution.Count == 0) return;

        var cache = (await _patientInsulinRepository.GetAllAsync(ct)).ToList();

        foreach (var record in needsResolution)
        {
            record.InsulinContext = await ResolveOrCreatePatientInsulinAsync(
                record.InsulinContext!, role, cache, origin, ct);
        }
    }

    /// <summary>
    /// Links the context to the person's insulin (<see cref="PatientInsulinLinker.Link(TreatmentInsulinContext, PatientInsulin)"/>),
    /// or creates one from the <see cref="TreatmentInsulinContext"/> catalog data. Returns a new context with the
    /// real <c>PatientInsulinId</c> populated.
    /// </summary>
    private async Task<TreatmentInsulinContext> ResolveOrCreatePatientInsulinAsync(
        TreatmentInsulinContext context,
        InsulinRole role,
        List<PatientInsulin> cache,
        WriteOrigin origin,
        CancellationToken ct)
    {
        if (!context.NamesAnInsulin())
            return context;

        if (PatientInsulinLinker.Link(context, cache, role) is { } linked)
            return linked;

        var name = context.InsulinName;
        var formulation = InsulinCatalog.MatchName(name);
        var newInsulin = new PatientInsulin
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            InsulinCategory = formulation?.Category ?? (role == InsulinRole.Basal
                ? InsulinCategory.LongActing
                : InsulinCategory.RapidActing),
            FormulationId = formulation?.Id,
            Dia = context.Dia,
            Peak = context.Peak,
            Concentration = context.Concentration,
            Role = role == InsulinRole.Basal ? InsulinRole.Basal : InsulinRole.Bolus,
            IsCurrent = true,
        };
        if (context.Curve is { } curve)
            newInsulin.Curve = curve;
        newInsulin.IsPrimary = newInsulin.TakesPrimaryAmong(cache);

        var created = await _patientInsulinRepository.CreateAsync(newInsulin, origin, ct);
        if (created.IsPrimary)
            await _patientInsulinRepository.SetPrimaryAsync(created.Id, CancellationToken.None);
        cache.Add(created);

        Logger.LogInformation(
            "Auto-created PatientInsulin '{Name}' (role={Role}, id={Id}) from connector import",
            created.Name, role, created.Id);

        return context with { PatientInsulinId = created.Id };
    }
}
