using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// <see cref="ITreatmentService"/>, the legacy treatment module's one public face. Reads are served through <see cref="ITreatmentCache"/>
/// with fallback to <see cref="ITreatmentStore"/>; every legacy treatment write goes through here, to
/// <see cref="ITreatmentStore"/> or <see cref="ITreatmentDecomposer"/>, with event notification via
/// <see cref="IDataEventSink{T}"/>.
/// </summary>
/// <seealso cref="ITreatmentService"/>
/// <seealso cref="ITreatmentStore"/>
/// <seealso cref="ITreatmentDecomposer"/>
/// <seealso cref="IobCalculator"/>
/// <seealso cref="CobCalculator"/>
internal class TreatmentService : ITreatmentService
{
    private const int DefaultCount = 100;
    private const int DefaultFindCount = 1000;

    private readonly ITreatmentStore _store;
    private readonly ITreatmentDecomposer _decomposer;
    private readonly ITreatmentCache _cache;
    private readonly IDataEventSink<Treatment> _events;
    private readonly ILogger<TreatmentService> _logger;
    private readonly IDocumentProcessingService _processing;
    private readonly IRejectedUploadRecorder? _rejected;
    private readonly ITreatmentUpstreamDeletion? _upstreamDeletion;
    private readonly IServiceProvider? _services;
    private readonly HiddenTreatmentCopies? _hiddenCopies;
    private readonly OverlappingWrites? _overlapping;

    /// <summary>
    /// Initializes a new instance of <see cref="TreatmentService"/>.
    /// </summary>
    /// <param name="store">The treatment store for query and write operations.</param>
    /// <param name="decomposer">The treatment decomposer for patch and bulk delete operations.</param>
    /// <param name="cache">The treatment cache for read-through caching.</param>
    /// <param name="events">The event sink for broadcasting create/update/delete events.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="processing">Settles the time a patch of <c>created_at</c> gives.</param>
    /// <param name="rejected">Keeps the treatments a create refused; none in tests that do not look.</param>
    /// <param name="upstreamDeletion">None where no write-back connector is installed.</param>
    /// <param name="services">The request's services; none in tests that send no history-clamped writer.</param>
    /// <param name="hiddenCopies">Told of the record changes of the service's scope; none in tests that link no copies.</param>
    /// <param name="overlapping">The writes that overlap this scope's; none in tests of one write.</param>
    public TreatmentService(
        ITreatmentStore store,
        ITreatmentDecomposer decomposer,
        ITreatmentCache cache,
        IDataEventSink<Treatment> events,
        ILogger<TreatmentService> logger,
        IDocumentProcessingService processing,
        IRejectedUploadRecorder? rejected = null,
        ITreatmentUpstreamDeletion? upstreamDeletion = null,
        IServiceProvider? services = null,
        HiddenTreatmentCopies? hiddenCopies = null,
        OverlappingWrites? overlapping = null)
    {
        _overlapping = overlapping;
        _hiddenCopies = hiddenCopies;
        _services = services;
        _rejected = rejected;
        _upstreamDeletion = upstreamDeletion;
        _store = store;
        _decomposer = decomposer;
        _cache = cache;
        _events = events;
        _logger = logger;
        _processing = processing;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Treatment>> GetTreatmentsAsync(
        string? find = null, int? count = null, int? skip = null,
        CancellationToken cancellationToken = default)
    {
        var query = new TreatmentQuery
        {
            Find = find,
            Count = count ?? (string.IsNullOrEmpty(find) ? DefaultCount : DefaultFindCount),
            Skip = skip ?? 0
        };

        var cached = await _cache.GetOrComputeAsync(
            query,
            () => _store.QueryAsync(query, cancellationToken),
            cancellationToken);

        return cached ?? await _store.QueryAsync(query, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Treatment>> GetTreatmentsAsync(
        int count, int skip = 0, CancellationToken cancellationToken = default)
    {
        return await GetTreatmentsAsync(null, count, skip, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Treatment?> GetTreatmentByIdAsync(
        string id, CancellationToken cancellationToken = default)
    {
        return await _store.GetByIdAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public Task<Treatment?> GetLatestTreatmentOfTypeAsync(
        string eventType, long fromMills, long toMills, CancellationToken cancellationToken = default) =>
        _store.GetLatestOfTypeAsync(eventType, fromMills, toMills, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> IsTreatmentDeletedByUserAsync(
        string id, CancellationToken cancellationToken = default)
        => (await _store.GetTombstonesAsync(id, cancellationToken)).Any(t => t.DeletedByUser);

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredTombstone>> GetTreatmentTombstonesAsync(
        string id, CancellationToken cancellationToken = default)
        => _store.GetTombstonesAsync(id, cancellationToken);

    /// <inheritdoc />
    public async Task<IEnumerable<Treatment>> QueryTreatmentsAsync(
        TreatmentQuery query, CancellationToken cancellationToken = default) =>
        await _store.QueryAsync(query, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Treatment>> GetTreatmentsByRangeAsync(
        long fromMills, long toMills, CancellationToken cancellationToken = default)
    {
        return await _store.GetByRangeAsync(fromMills, toMills, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string?> FindSameEventIdAsync(
        Treatment treatment, CancellationToken cancellationToken = default) =>
        (await FindSameEventAsync(treatment, _store, cancellationToken))?.Id;

    /// <inheritdoc />
    /// <remarks>
    /// The stored meal is found in a scope that reads as no one (<see cref="TenantJobScope"/>), and only the
    /// match decision reads it. The meal is written under its legacy id with the client ids it keeps
    /// (<see cref="TreatmentClientId.KeepStored"/>), split as <see cref="CreateV1TreatmentsAsync"/> splits it. A
    /// POST's replace is an upload, as <see cref="ReplaceV1TreatmentAsync"/> writes a shown meal, and a PUT's is
    /// an edit, as <see cref="UpdateV1TreatmentAsync"/> writes one. The answer is as <see cref="HiddenMatchEcho"/>
    /// says. A hidden meal stored without a legacy id is not matched, so a clamped re-send of it is stored again.
    /// </remarks>
    public async Task<Treatment?> ReplaceHiddenSameEventAsync(
        Treatment treatment, bool upload, CancellationToken cancellationToken = default)
    {
        if (_services is null
            || !PreBolusSplit.Applies(treatment)
            || _services.GetService<ICategoryReadContext>() is not { IsHistoryClamped: true })
            return null;

        Treatment? stored;
        await using (var job = TenantJobScope.Open(
                         _services, _services.GetRequiredService<ITenantAccessor>().Context, SameEventActor))
            stored = await FindSameEventAsync(treatment, job.ServiceProvider.GetRequiredService<ITreatmentStore>(), cancellationToken);
        if (stored is not { LegacyId: { Length: > 0 } key })
            return null;

        // Stryker disable once Conditional,Boolean : only HistoryClampedResendIntegrationTests reaches this path, whose PUT and POST cases pin each mode and the split
        var written = await CreateAsync(
            [MealOver(treatment, stored, key)], splitPreBolus: true, WriteOrigin.Live,
            upload ? TreatmentWriteMode.Upload : TreatmentWriteMode.Edit, cancellationToken);
        // Stryker disable once Linq : only HistoryClampedResendIntegrationTests reaches this path, and a write of one meal lands one
        return HiddenMatchEcho(TreatmentEcho.InSubmittedOrder(written).FirstOrDefault());
    }

    /// <summary>
    /// <paramref name="treatment"/> as the meal it replaces is written: under <paramref name="key"/>, keeping the
    /// client ids <paramref name="stored"/> holds (<see cref="TreatmentClientId.KeepStored"/>).
    /// </summary>
    private static Treatment MealOver(Treatment treatment, Treatment stored, string? key)
    {
        var meal = treatment.ShallowCopy();
        meal.AdditionalProperties = treatment.AdditionalProperties is { } extra ? new(extra) : null;
        TreatmentClientId.KeepStored(meal, stored);
        meal.Id = key;
        return meal;
    }

    /// <summary>The audit actor of the read that matches a re-sent meal to one the writer's history clamp hides.</summary>
    private const string SameEventActor = "treatment-same-event";

    /// <summary>
    /// The answer to a meal <see cref="ReplaceHiddenSameEventAsync"/> wrote over a stored one the writer's
    /// history clamp hides: the treatment as written, under the stored meal's id, as Nightscout and an
    /// unclamped writer are answered. It is the one stored value a clamped writer is answered
    /// (<see cref="Infrastructure.Data.Extensions.HistoryClampLiftExtensions"/>).
    /// </summary>
    private static Treatment? HiddenMatchEcho(Treatment? written) => written;

    /// <summary>
    /// The stored treatment <see cref="ITreatmentService.FindSameEventIdAsync"/> names, as
    /// <paramref name="store"/> reads it.
    /// </summary>
    private static async Task<Treatment?> FindSameEventAsync(
        Treatment treatment, ITreatmentStore store, CancellationToken cancellationToken)
    {
        if (treatment.Mills <= 0)
            return null;

        var asStored = PreBolusSplit.AsStored(treatment);
        var stored = new List<Treatment>();
        foreach (var at in new[] { asStored.Mills, treatment.Mills }.Distinct())
            stored.AddRange((await store.GetByRangeAsync(at, at, cancellationToken)).Where(t => !string.IsNullOrEmpty(t.Id)));

        // NIGHTSCOUT-COMPAT: when no record matches the meal as it is stored, it is matched as sent,
        // with its carbs at its own time, as a meal stored whole (by the socket's dbAdd, or before the
        // split) still holds them. Nightscout keeps the re-send beside it, which counts the carbs
        // twice. The carbs split off another meal are not a meal stored whole.
        return (stored.FirstOrDefault(t => TreatmentFallbackKey.Matches(asStored, t, withAmounts: true))
                ?? stored.FirstOrDefault(t => t.PreBolusMealId is null && TreatmentFallbackKey.Matches(treatment, t, withAmounts: true)));
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Treatment>> GetTreatmentsModifiedSinceAsync(
        long lastModifiedMills, int limit = 500, CancellationToken cancellationToken = default)
    {
        return await _store.GetModifiedSinceAsync(lastModifiedMills, limit, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BulkWrite<Treatment>> CreateTreatmentsAsync(
        IEnumerable<Treatment> treatments, WriteOrigin origin = WriteOrigin.Live,
        CancellationToken cancellationToken = default) =>
        CreateAsync(treatments, splitPreBolus: false, origin, TreatmentWriteMode.Upload, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// As <see cref="CreateTreatmentsAsync"/>, with each meal split by <see cref="PreBolusSplit"/>.
    /// </remarks>
    public Task<BulkWrite<Treatment>> CreateV1TreatmentsAsync(
        IEnumerable<Treatment> treatments, WriteOrigin origin = WriteOrigin.Live, bool upload = true,
        CancellationToken cancellationToken = default) =>
        CreateAsync(
            treatments, splitPreBolus: true, origin, upload ? TreatmentWriteMode.Upload : TreatmentWriteMode.Edit,
            cancellationToken);

    /// <inheritdoc />
    public async Task<DecompositionResult> ImportTreatmentsAsync(
        IReadOnlyList<Treatment> treatments, CancellationToken cancellationToken = default)
    {
        _processing.PurifyDocuments(treatments);

        return await _decomposer.DecomposeBatchAsync(treatments, WriteOrigin.Backfill, cancellationToken);
    }

    /// <inheritdoc />
    public Task<long> CountTreatmentsAsync(string? find = null, CancellationToken cancellationToken = default) =>
        _store.CountAsync(find, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTime>> GetStoredIdsFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        _decomposer.GetLegacyIdsFromSourceAsync(source, from, to, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<Treatment, StoredTreatmentKey>> GetKeptDosesAsync(
        string source, IReadOnlyCollection<Treatment> treatments, CancellationToken cancellationToken = default) =>
        _decomposer.GetKeptDosesAsync(source, treatments, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredTreatmentKey>> GetOpenSpansFromSourceAsync(
        string source, StoredTreatmentKey? after, int limit, CancellationToken cancellationToken = default) =>
        _decomposer.GetOpenSpansFromSourceAsync(source, after, limit, cancellationToken);

    /// <inheritdoc />
    public Task<int> DeleteFromSourceAsync(
        string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default) =>
        _decomposer.DeleteFromSourceAsync(source, legacyIds, cancellationToken);

    /// <inheritdoc />
    public Task<int> RekeyClientIdRecordsAsync(
        string source, IReadOnlyList<Treatment> treatments, CancellationToken cancellationToken = default) =>
        _decomposer.RekeyClientIdRecordsAsync(source, treatments, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlySet<Treatment>> ResolveStoredIdentitiesAsync(
        IReadOnlyList<Treatment> treatments, CancellationToken cancellationToken = default) =>
        _decomposer.ResolveStoredIdentitiesAsync(treatments, cancellationToken);

    /// <inheritdoc />
    public Task<TreatmentRepublish> SelectForRepublishAsync(
        string source, IReadOnlyList<Treatment> treatments, CancellationToken cancellationToken = default) =>
        _decomposer.SelectForRepublishAsync(source, treatments, cancellationToken);

    /// <inheritdoc />
    public async Task<int> RepublishSpansAsync(
        string source, IReadOnlyList<Treatment> treatments, WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        _processing.PurifyDocuments(treatments);
        var began = Begin();
        var written = await _decomposer.RepublishSpansAsync(source, treatments, origin, cancellationToken);
        if (origin == WriteOrigin.Live)
            await AnnounceCreatedAsync([.. written.Select(t =>
                new StoredTreatment.Unnamed(t) { Updated = true, Source = source })], began);

        return written.Count;
    }

    private async Task<BulkWrite<Treatment>> CreateAsync(
        IEnumerable<Treatment> treatments, bool splitPreBolus, WriteOrigin origin, TreatmentWriteMode mode,
        CancellationToken cancellationToken)
    {
        var began = Begin();
        var treatmentList = treatments.ToList();
        _processing.PurifyDocuments(treatmentList);

        if (splitPreBolus)
            treatmentList = await SplitPreBolusAsync(treatmentList, cancellationToken);

        var stored = new List<StoredTreatment>();
        _hiddenCopies?.Take();
        try
        {
            var created = await _store.CreateAsync(treatmentList, origin, cancellationToken, stored, mode);
            await RecordRejectedAsync(created);
            return created;
        }
        catch (TreatmentBatchFailedException failed)
        {
            await RecordRejectedAsync(failed.Written);
            if (failed.InnerException is OperationCanceledException canceled && cancellationToken.IsCancellationRequested)
                ExceptionDispatchInfo.Throw(canceled);
            throw;
        }
        finally
        {
            // Announce what committed, whatever ended the batch.
            if (origin == WriteOrigin.Live)
                await AnnounceCreatedAsync(stored, began, _hiddenCopies?.Take());
        }
    }

    /// <summary>
    /// Announces stored treatments as reads serve them, for the reason <see cref="PatchTreatmentAsync"/>
    /// reads its record back: a create returns the id of the record it wrote, and a carb intake paired
    /// into a meal is served under its bolus's. Treatments served as one are announced once. One that
    /// updated a stored record (<see cref="StoredTreatment.Updated"/>) is announced as the update it
    /// is, so write-back looks for the copy upstream holds before writing, as for any edit: sent as a
    /// create, unlooked-for, it would store a second copy beside one held under another form. A live
    /// treatment the create deleted (<see cref="StoredTreatment.Deleted"/>) is announced as a delete.
    /// </summary>
    /// <param name="stored">What the create stored.</param>
    /// <param name="began"><see cref="Begin"/> of the create.</param>
    /// <param name="linked">
    /// The records it linked as copies. Write-back is told of a hidden copy as of any other treatment;
    /// a client is told only of what they changed of the treatments reads serve (<see cref="ServedChangesAsync"/>).
    /// </param>
    private async Task AnnounceCreatedAsync(IReadOnlyList<StoredTreatment> stored, long began, LinkedCopies? linked = null)
    {
        foreach (var deleted in stored.OfType<StoredTreatment.Deleted>())
            await AnnounceInvalidatedAsync(deleted.Created, began);

        stored = [.. stored.Where(s => s is not StoredTreatment.Deleted)];
        if (stored.Count == 0)
            return;

        var readBack = await ReadBackAsync(stored);
        var served = new List<Treatment>(stored.Count);
        var updated = new HashSet<Treatment>(ReferenceEqualityComparer.Instance);
        var unread = new List<StoredTreatment>();
        for (var i = 0; i < stored.Count; i++)
        {
            var created = stored[i].Created;
            if (readBack is not null && readBack.Served[i] is null)
                _logger.LogWarning("Created treatment {Id} did not read back", created.Id);

            var read = readBack?.Served[i];
            if (read is null)
                unread.Add(stored[i]);
            var announced = read ?? NamingItsRecord(stored[i]);
            // A state span reads back with no data source, and a treatment not read back has the upload's.
            announced.DataSource = read?.DataSource ?? stored[i].Source;
            served.Add(announced);
            if (stored[i].Updated)
                updated.Add(announced);
        }

        var unshown = linked is null
            ? []
            : stored.Where((s, i) => s.NamedBy is { } row
                    && (!IsShownBy(row, readBack?.Served[i]) || readBack?.BesideCopies.Contains(row.Id) == true))
                .Select(s => s.NamedBy!.Value).ToHashSet();
        var distinct = served.DistinctBy(t => t.Id).ToList();
        List<Treatment> inserted = [.. distinct.Where(t => !updated.Contains(t))];
        List<Treatment> reuploads = [.. distinct.Where(updated.Contains)];
        IReadOnlyList<ServedChange> written = [.. served.Select(t => new ServedChange(t, !updated.Contains(t)))];
        var told = linked is null || (linked.Hidden.Count == 0 && linked.Joined.Count == 0 && unshown.Count == 0)
            ? new ToldChanges([.. written.DistinctBy(change => change.Served.Id)])
            : await ServedChangesAsync(stored, written, linked, unshown);
        await TellClientsAsync(told, [.. stored.SelectMany(s => s.InsertedRows.Concat(s.UpdatedRows))], began);

        var groups = GroupsByRow(told);
        foreach (var treatment in unread)
        {
            if (treatment.NamedBy is { } row)
                groups[row.Id] = [.. groups.GetValueOrDefault(row.Id) ?? [], .. treatment.InsertedRows, .. treatment.UpdatedRows];
        }

        await SendCreatedUpstreamAsync(inserted, groups, began);
        foreach (var reupload in reuploads)
            await SendUpstreamAsync(reupload, groups, began);
    }

    /// <summary>
    /// The treatment as the create returned it, with the identity a read would have given it: without its row and its
    /// legacy id, an overlapping delete is not found and its copy upstream can never be removed.
    /// </summary>
    private static Treatment NamingItsRecord(StoredTreatment stored)
    {
        var created = stored.Created;
        created.LegacyId ??= stored.LegacyId;
        if (stored.NamedBy is { } row)
        {
            created.RecordId ??= row.Id;
            if (row.Model == typeof(Bolus))
                created.CarbsRecordId ??= stored.Records.OfType<CarbIntake>().FirstOrDefault()?.Id;
        }

        return created;
    }

    /// <summary>
    /// Sends created treatments upstream in one batch, without those a delete overtook, and then settles each one
    /// another write changed during the send (<see cref="SendUpstreamAsync"/>).
    /// </summary>
    private async Task SendCreatedUpstreamAsync(
        IReadOnlyList<Treatment> inserted, IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> groups, long began)
    {
        var since = began;
        var moved = _overlapping?.TakeMoved([.. inserted.SelectMany(t => RowsAndCopiesOf(t, groups))], ref since) ?? [];
        var sending = new List<Treatment>(inserted.Count);
        foreach (var treatment in inserted)
        {
            var current = moved.Count > 0 && RowsAndCopiesOf(treatment, groups).Any(moved.Contains)
                ? (await ReadForUpstreamAsync(treatment)).Current
                : treatment;
            if (current is not null)
                sending.Add(current);
        }

        sending = [.. sending.DistinctBy(t => t.Id)];
        if (sending.Count > 0)
            await _events.OnCreatedAsync(sending, CancellationToken.None);
        foreach (var treatment in sending)
            await SendUpstreamAsync(treatment, groups, since, sent: true);
    }

    /// <summary>
    /// Sends a stored treatment upstream, so that upstream ends with what reads serve whatever other write changed
    /// it meanwhile (<see cref="OverlappingWrites"/>). It is read again only when another write noted it: before the
    /// send, one that is gone is not sent; after it, one that changed is sent again and the copy of one that is gone
    /// is removed.
    /// </summary>
    /// <param name="written">The treatment as the write left it.</param>
    /// <param name="groups">The duplicate groups the write touched, since a delete notes the copy reads serve.</param>
    /// <param name="since">When the write began, or when its notes were last looked for.</param>
    /// <param name="sent">Whether it has already gone upstream.</param>
    /// <remarks>Uncancellable, since the write has committed.</remarks>
    private async Task SendUpstreamAsync(
        Treatment written, IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> groups, long since, bool sent = false)
    {
        HashSet<Guid> watched = [.. RowsAndCopiesOf(written, groups)];
        HashSet<Guid> held = [.. RowsOf(written)];
        var current = written;
        var settled = sent;
        while (true)
        {
            if (_overlapping?.TakeMoved(watched, ref since) is { Count: > 0 })
            {
                (var read, current) = await ReadForUpstreamAsync(written);
                if (!read)
                    return;

                // A write that changed the kind of the treatment stored it in another row.
                if (current is not null)
                {
                    watched.UnionWith(RowsAndCopiesOf(current, groups));
                    held.UnionWith(RowsOf(current));
                }
            }
            else if (settled)
            {
                return;
            }

            if (current is not null)
            {
                await _events.OnUpdatedAsync(current, CancellationToken.None);
                sent = true;
            }
            else if (sent && _upstreamDeletion is not null
                && await ReadDeletedSentAsync(held) is { Count: > 0 } legacyIds)
            {
                await _upstreamDeletion.DeleteUpstreamAsync(written, legacyIds, CancellationToken.None);
            }

            settled = true;
        }
    }

    /// <summary>What to send upstream of <paramref name="written"/> now, or no treatment when it is not found.</summary>
    /// <remarks>
    /// A failed read answers no treatment either: a dose that may be deleted is not sent. A hidden copy goes upstream
    /// as it was written, since its id is served with another record's content. A temp basal of a duplicate group keeps
    /// the id it was written under: two copies written together are served under one, and both go upstream.
    /// </remarks>
    private async Task<(bool Read, Treatment? Current)> ReadForUpstreamAsync(Treatment written)
    {
        if ((written.LegacyId ?? written.Id) is not { Length: > 0 } id)
            return (true, written);

        try
        {
            var now = await _store.GetByIdAsync(id, CancellationToken.None);
            if (now is null)
                return (true, null);
            if (now.RecordId != written.RecordId && (written.LegacyId is null || now.LegacyId != written.LegacyId))
                return (true, written);

            now.DataSource ??= written.DataSource;
            if (now.Copies is not null && now.RecordId == written.RecordId)
                now.Id = written.Id;
            return (true, now);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "Treatment {Id}, which an overlapping write changed, could not be read to send it upstream", id);
            return (false, null);
        }
    }

    /// <summary><see cref="ITreatmentStore.GetDeletedSentLegacyIdsAsync"/>, or none when the read fails.</summary>
    private async Task<IReadOnlySet<string>> ReadDeletedSentAsync(IReadOnlyCollection<Guid> rows)
    {
        try
        {
            return await _store.GetDeletedSentLegacyIdsAsync(rows, CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "Whether a deleted treatment has a copy upstream could not be read");
            return new HashSet<string>();
        }
    }

    /// <summary>The rows of <paramref name="treatment"/> and of the groups they are in.</summary>
    private static IReadOnlyCollection<Guid> RowsAndCopiesOf(
        Treatment treatment, IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> groups) =>
        [.. RowsOf(treatment).SelectMany(row => groups.TryGetValue(row, out var group) ? group.Append(row) : [row]).Distinct()];

    /// <summary>The duplicate group of each row that is in one of <paramref name="told"/>'s.</summary>
    private static Dictionary<Guid, IReadOnlyList<Guid>> GroupsByRow(ToldChanges told) =>
        told.Groups
            .SelectMany(group => group.Select(row => (Row: row, Group: group)))
            .DistinctBy(member => member.Row)
            .ToDictionary(member => member.Row, member => member.Group);

    /// <inheritdoc cref="OverlappingWrites.Begin"/>
    private long Begin() => _overlapping?.Begin() ?? 0;

    /// <summary>
    /// Tells clients of a delete that has committed and took every copy of the treatment, and the writes that overlap it
    /// of its rows.
    /// </summary>
    private async Task AnnounceDeletedAsync(Treatment deleted)
    {
        IEnumerable<Guid> copies = deleted.Copies is { } dose ? dose.Ids.Keys : [];
        _overlapping?.Note([.. RowsOf(deleted).Union(copies)]);
        foreach (var document in DocumentsOf(deleted))
            await SendDeletedAsync(document);
    }

    /// <summary>
    /// Tells clients of a treatment a write with <c>isValid: false</c> deleted. Such a write takes only the record it
    /// names, so a copy of the dose may still be served, under the id clients hold or, when the deleted row gave the
    /// dose that id, under its own.
    /// </summary>
    /// <remarks>
    /// When what is left cannot be read, nothing is sent: a removal of the id the dose is served under would take a
    /// delivered dose from clients.
    /// </remarks>
    private async Task AnnounceInvalidatedAsync(Treatment deleted, long began)
    {
        if (deleted.Copies is not { } copies)
        {
            await AnnounceDeletedAsync(deleted);
            return;
        }

        Guid[] rows = [.. copies.Ids.Keys];
        _overlapping?.Note(rows);
        ServedRows left;
        IReadOnlyList<Treatment> removed;
        try
        {
            left = await _store.ReadServedRowsAsync(rows, CancellationToken.None);
            var listed = left.Served.Select(t => t.Id).ToHashSet();
            (_, removed) = await ReadUnlistedAsync([.. DocumentsOf(deleted).Where(d => !listed.Contains(d.Id))]);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "The copies of deleted treatment {Id} could not be read", copies.ServedId);
            return;
        }

        foreach (var document in removed)
            await SendDeletedAsync(document);

        List<ServedChange> changes =
        [
            .. left.Served
                .Where(t => t.RecordId is { } row && copies.Ids.ContainsKey(row))
                .Select(t => new ServedChange(t, Created: t.Id != copies.ServedId)),
        ];
        if (changes.Count > 0)
            await TellClientsAsync(new ToldChanges(changes) { Groups = left.Groups }, rows, began);
    }

    /// <summary>
    /// <paramref name="treatment"/> under each id a client may hold it by: the one it is served under, then those of its
    /// copies (<see cref="TreatmentCopies.Ids"/>).
    /// </summary>
    private static IReadOnlyList<Treatment> DocumentsOf(Treatment treatment)
    {
        if (treatment.Copies is not { } copies)
            return [treatment];

        return [.. copies.Ids.Values.Prepend(copies.ServedId).Distinct().Select(Under)];

        Treatment Under(string id)
        {
            var document = treatment.ShallowCopy();
            document.Id = id;
            return document;
        }
    }

    /// <summary>Uncancellable, since the delete has committed.</summary>
    private async Task SendDeletedAsync(Treatment deleted)
    {
        await _events.OnDeletedAsync(deleted, CancellationToken.None);
        if (deleted.Id is { } document)
            _overlapping?.Forget(document);
    }

    private static IEnumerable<Guid> RowsOf(Treatment treatment) =>
        new[] { treatment.RecordId, treatment.CarbsRecordId }.OfType<Guid>();

    /// <summary>
    /// Sends <paramref name="told"/>, and again what another write changed meanwhile, so that the last event a client
    /// receives is what reads serve (<see cref="OverlappingWrites"/>).
    /// </summary>
    /// <param name="told">What to tell.</param>
    /// <param name="rows">The rows the write inserted or wrote over.</param>
    /// <param name="began"><see cref="Begin"/> of the write.</param>
    /// <remarks>
    /// A group clients hold under another id (<see cref="ServedCopies.Untold"/>) is not corrected here: reads serve it
    /// under an id no client holds, which this write would add as a second dose. The write that started the group began
    /// before this one linked to it, so it finds this one's note, or has sent its document already.
    /// <para>
    /// A document sent after the delete of its row is stored again by a v3 client, so it is removed again
    /// (<see cref="ReadUnlistedAsync"/>). Every copy of such a row is read, since one may still serve the dose.
    /// </para>
    /// </remarks>
    private async Task TellClientsAsync(ToldChanges told, IReadOnlyCollection<Guid> rows, long began)
    {
        if (_overlapping is null)
        {
            await SendAsync(told.Changes);
            return;
        }

        Guid[] all =
        [
            .. rows
                .Concat(told.Groups.SelectMany(group => group))
                .Concat(told.Changes.SelectMany(c => RowsOf(c.Served)))
                .Distinct(),
        ];
        var heldElsewhere = told.Groups.Where(group => group.Any(told.Untold.Contains)).SelectMany(group => group)
            .Concat(told.Untold).ToHashSet();
        _overlapping.Note(all);
        var first = AsClientsHold(told, _overlapping, began);
        var sent = first.Select(change => change.Served).ToList();
        await SendAsync(first);
        await _overlapping.CorrectAsync([.. all.Except(heldElsewhere)], async moved =>
        {
            var touched = sent.Where(t => RowsOf(t).Any(moved.Contains)).ToList();
            var written = moved.Concat(touched.SelectMany(RowsOf)).ToHashSet();
            var copies = told.Groups.Where(group => group.Any(written.Contains)).SelectMany(group => group);
            var now = await _store.ReadServedRowsAsync(
                [.. written.Union(copies).Except(heldElsewhere)], CancellationToken.None);
            var (unlisted, removed) = await ReadUnlistedAsync(
                [.. touched.Where(t => now.Served.All(listed => listed.Id != t.Id))]);
            foreach (var document in removed)
                await SendDeletedAsync(document);

            // The carbs of a meal bring its bolus back with them.
            var served = now.Served.Concat(unlisted).DistinctBy(t => t.Id)
                .Where(t => t.RecordId is not { } record || !heldElsewhere.Contains(record));
            var changes = AsClientsHold(
                new ToldChanges([.. served.Select(t => new ServedChange(t, Created: false))]) { Groups = now.Groups },
                _overlapping, began);
            if (changes.Count > 0)
                await SendAsync(changes);

            var replaced = removed.Concat(changes.Select(change => change.Served)).Select(t => t.Id).ToHashSet();
            sent.RemoveAll(t => replaced.Contains(t.Id));
            sent.AddRange(changes.Select(change => change.Served));
        }, began);
    }

    /// <summary>
    /// Of <paramref name="documents"/>, which clients were sent and the read of their rows does not list: what their
    /// ids serve now, and those to remove.
    /// </summary>
    /// <remarks>
    /// A document is removed only when its id serves nothing and a deleted record is found under it: the writer's
    /// history clamp can hide a record that is still stored.
    /// </remarks>
    private async Task<(IReadOnlyList<Treatment> Served, IReadOnlyList<Treatment> Removed)> ReadUnlistedAsync(
        IReadOnlyList<Treatment> documents)
    {
        var served = new List<Treatment>();
        var removed = new List<Treatment>();
        foreach (var document in documents)
        {
            if (document.Id is not { } id)
                continue;

            var now = await _store.GetByIdAsync(id, CancellationToken.None);
            if (now is not null)
                served.Add(now);
            else if ((await _store.GetTombstonesAsync(id, CancellationToken.None)).Count > 0)
                removed.Add(document);
        }

        return (served, removed);
    }

    /// <summary>Uncancellable, since the write has committed.</summary>
    private Task SendAsync(IReadOnlyList<ServedChange> changes) =>
        _events.OnServedChangedAsync(
            [.. changes.Where(c => c.Created).Select(c => c.Served)],
            [.. changes.Where(c => !c.Created).Select(c => c.Served)],
            CancellationToken.None);

    /// <summary>
    /// The changes of <paramref name="told"/> without a dose an overlapping write already sent in another treatment,
    /// each a create only when no such write created it. A v1 client appends every created document, and drops an
    /// update of one it does not hold.
    /// </summary>
    private static List<ServedChange> AsClientsHold(ToldChanges told, OverlappingWrites overlapping, long began)
    {
        var copies = GroupsByRow(told);
        var sent = told.Changes.Select(change => change.Served.Id).OfType<string>().ToHashSet();
        var changes = new List<ServedChange>();
        foreach (var change in told.Changes)
        {
            if (change.Served is not { Id: { } document, RecordId: { } record })
            {
                changes.Add(change);
                continue;
            }

            var telling = overlapping.Tell(CopiesOf(record), document, sent, change.Created, began);
            if (telling == Telling.Elsewhere)
                continue;

            var holdsDocument = change.Created || telling != Telling.Unknown;
            var carbsElsewhere = change.Served.CarbsRecordId is { } carbs
                && overlapping.Tell(CopiesOf(carbs), document, sent, holdsDocument, began) == Telling.Elsewhere;
            changes.Add(new ServedChange(
                carbsElsewhere ? LegacyTreatmentTables.WithoutCarbs(change.Served) : change.Served,
                telling == Telling.Moved || (change.Created && telling == Telling.Unknown)));
        }

        return changes;

        IReadOnlyCollection<Guid> CopiesOf(Guid row) => copies.TryGetValue(row, out var group) ? group : [row];
    }

    /// <summary>
    /// Whether <paramref name="read"/>, the read-back of a treatment <paramref name="row"/> names, shows that row or
    /// the meal it is half of. A row whose id its duplicate group is served under is named by a read that shows another.
    /// </summary>
    private static bool IsShownBy(StoredTreatmentRow row, Treatment? read) =>
        read is not null && (read.RecordId is not { } shown || shown == row.Id || read.Id != row.Id.ToString());

    /// <summary>
    /// What a client is told of a write that linked records as copies or wrote over some, each treatment once:
    /// <paramref name="announced"/>, but for the treatments a record of a duplicate group names, whose changes the
    /// store reads.
    /// </summary>
    /// <remarks>
    /// When no read shows the writer the group a record joined, because the writer's history clamp hides it or the
    /// read failed, the record is not sent, whether it is a hidden copy or took the group over: clients hold the
    /// group already, and sent under its own id the record would count as a second dose. Nor is one sent whose group
    /// clients hold under another id (<see cref="ServedCopies.Untold"/>). The records written beside it that joined
    /// none are sent as the write left them.
    /// </remarks>
    private async Task<ToldChanges> ServedChangesAsync(
        IReadOnlyList<StoredTreatment> stored, IReadOnlyList<ServedChange> announced, LinkedCopies linked,
        IReadOnlySet<StoredTreatmentRow> unshown)
    {
        var insertedRows = stored.SelectMany(s => s.InsertedRows).ToHashSet();
        var updatedRows = stored.SelectMany(s => s.UpdatedRows).ToHashSet();
        var hiddenRows = linked.Hidden.SelectMany(ids => ids).ToHashSet();
        var joinedRows = linked.Joined.SelectMany(ids => ids).ToHashSet();
        var readFailed = false;
        ServedCopies copies;
        try
        {
            copies = await _store.ReadServedCopiesAsync(
                new CopyWrite(
                    linked, insertedRows, updatedRows, unshown.ToLookup(row => row.Model, row => row.Id),
                    [.. stored.SelectMany(s => s.RemovedCarbs)]),
                CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(
                ex, "The duplicate groups of {Count} treatment records could not be read",
                hiddenRows.Union(joinedRows).Union(unshown.Select(row => row.Id)).Count());
            copies = new ServedCopies(new HashSet<Guid>(), [], joinedRows);
            readFailed = true;
        }

        foreach (var change in copies.Changes)
            change.Served.DataSource ??= stored.FirstOrDefault(s => s.NamedBy is { } row && row.Id == change.Served.RecordId)?.Source;

        return new ToldChanges(
        [
            .. announced
                .SelectMany((change, i) => Told(stored[i], change))
                .Concat(copies.Changes)
                .GroupBy(change => change.Served.Id)
                .Select(same => new ServedChange(same.First().Served, same.Any(change => change.Created))),
        ])
        {
            Groups = copies.Groups,
            Untold = copies.Untold,
        };

        IEnumerable<ServedChange> Told(StoredTreatment treatment, ServedChange change)
        {
            if (treatment.NamedBy is not { } row)
                return [change];
            if (copies.Records.Contains(row.Id))
                return [];
            var partHidden = hiddenRows.Contains(row.Id)
                || (unshown.Contains(row) && treatment.Records.Any(record => hiddenRows.Contains(record.Id)));
            if (!partHidden && readFailed && IsHeld(treatment, row, change))
                return [change with { Created = false }];
            if (!partHidden && !copies.Untold.Contains(row.Id)
                && !(IsMealHalf(row) && treatment.Records.Any(record => copies.Untold.Contains(record.Id))))
                return [change];
            return LegacyTreatmentTables
                .AssembleWritten(
                [
                    .. treatment.Records.Where(r =>
                        !hiddenRows.Contains(r.Id) && !copies.Untold.Contains(r.Id) && !copies.Records.Contains(r.Id)),
                ])
                .Select(served => new ServedChange(served, served.RecordId is { } id && insertedRows.Contains(id)));
        }

        static bool IsMealHalf(StoredTreatmentRow row) => row.Model == typeof(Bolus) || row.Model == typeof(CarbIntake);

        // A row that joined a stored group is served under the id of the copy clients hold.
        bool IsHeld(StoredTreatment treatment, StoredTreatmentRow row, ServedChange change) =>
            treatment is StoredTreatment.Named
            && (row.Model == typeof(StateSpan)
                ? joinedRows.Contains(row.Id)
                : Guid.TryParse(change.Served.Id, out var held) && held != row.Id && !insertedRows.Contains(held));
    }

    /// <returns><c>null</c> when the read failed.</returns>
    /// <remarks>The write has committed, so a failed read-back announces the treatments as written.</remarks>
    private async Task<TreatmentReadBack?> ReadBackAsync(IReadOnlyList<StoredTreatment> stored)
    {
        try
        {
            return await _store.ReadBackAsync(stored, CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "{Count} created treatments could not be read back", stored.Count);
            return null;
        }
    }

    /// <summary>
    /// <see cref="PreBolusSplit"/> over a batch. A meal whose id the user deleted keeps its carbs
    /// deleted too: its bolus is refused under that id, and its carbs would otherwise be written
    /// fresh under their own. The meals it splits have their ids settled first, as the carbs take an
    /// id derived from the meal's.
    /// </summary>
    private async Task<List<Treatment>> SplitPreBolusAsync(List<Treatment> treatments, CancellationToken ct)
    {
        await _decomposer.SettleIdentitiesAsync([.. treatments.Where(PreBolusSplit.Applies)], ct);
        var meals = treatments.Select(t => PreBolusSplit.Split(t, TreatmentDecomposer.NormalizeIdentity)).ToList();
        var split = meals.Where(halves => halves.Count == 2).Select(halves => halves[0].Id!).ToList();
        if (split.Count == 0)
            return [.. meals.SelectMany(halves => halves)];

        await _decomposer.SettleSplitCarbsIdsAsync([.. meals.Where(halves => halves.Count == 2).Select(halves => halves[1])], ct);

        var deleted = await _decomposer.GetDeletedByUserAsync(split, ct);
        return [.. meals.SelectMany(halves =>
            halves.Count == 2 && deleted.Contains(halves[0].Id!) ? halves.Take(1) : halves)];
    }

    /// <summary>
    /// Keeps an update the store refused for its data as a rejected upload, as a create's refusal
    /// is kept, and returns what tells the caller it was refused.
    /// </summary>
    private async Task<TreatmentRefusedException> RefuseAsync(Treatment treatment, Exception ex)
    {
        var rejection = TreatmentRefusal.Reject(_logger, 0, treatment, ex);
        if (_rejected is not null)
            await _rejected.RecordTreatmentsAsync([rejection], CancellationToken.None);
        return new TreatmentRefusedException(rejection.Reason, ex);
    }

    /// <summary>
    /// Runs an edit and answers a refusal of its data (<see cref="RefuseAsync"/>) for the treatment
    /// <paramref name="attempted"/> names once the edit has built it; a refusal before that is rethrown.
    /// </summary>
    private async Task<T> RefusingAsync<T>(Func<Treatment?> attempted, Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch (DbUpdateException ex) when (StoreRefusal.ReasonFor(ex) is not null && attempted() is { } treatment)
        {
            throw await RefuseAsync(treatment, ex);
        }
        catch (TreatmentMappingException ex) when (attempted() is { } treatment)
        {
            throw await RefuseAsync(treatment, ex);
        }
    }

    private Task RecordRejectedAsync(BulkWrite<Treatment> written) =>
        _rejected is not null && written.Rejected.Count > 0
            ? _rejected.RecordTreatmentsAsync(written.Rejected, CancellationToken.None)
            : Task.CompletedTask;

    /// <inheritdoc />
    /// <returns>The updated <see cref="Treatment"/>, or <see langword="null"/> if not found.</returns>
    public Task<Treatment?> UpdateTreatmentAsync(
        string id, Treatment treatment, CancellationToken cancellationToken = default) =>
        UpdateAsync(id, treatment, TreatmentWriteMode.Edit, cancellationToken);

    private async Task<Treatment?> UpdateAsync(
        string id, Treatment treatment, TreatmentWriteMode mode, CancellationToken cancellationToken)
    {
        var began = Begin();
        var updated = await RefusingAsync(() => treatment, () => _store.UpdateAsync(id, treatment, mode, cancellationToken));
        if (updated is null) return null;

        await AnnounceWrittenAsync(updated, began);

        return updated;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A treatment <see cref="PreBolusSplit"/> leaves alone takes <see cref="UpdateTreatmentAsync"/>, and
    /// so does one sent with <c>isValid: false</c>, which deletes the stored record it names rather than
    /// writing a meal. A meal it splits is written as an edit under the stored record's upsert key, whose bolus half drops any carbs the meal held under that key.
    /// A PUT is an edit by id: it claims no stored part.
    /// NIGHTSCOUT-COMPAT: Nightscout's PUT stores the document as sent; a v1 PUT is split as the POST
    /// is, so a re-send cannot double the meal's carbs.
    /// </remarks>
    public Task<Treatment?> UpdateV1TreatmentAsync(
        string id, Treatment treatment, CancellationToken cancellationToken = default) =>
        WriteV1Async(id, treatment, TreatmentWriteMode.Edit, cancellationToken);

    /// <inheritdoc />
    /// <remarks>As <see cref="UpdateV1TreatmentAsync"/>, except that the write is an upload: it claims as a POST does.</remarks>
    public Task<Treatment?> ReplaceV1TreatmentAsync(
        string id, Treatment treatment, CancellationToken cancellationToken = default) =>
        WriteV1Async(id, treatment, TreatmentWriteMode.Upload, cancellationToken);

    private async Task<Treatment?> WriteV1Async(
        string id, Treatment treatment, TreatmentWriteMode mode, CancellationToken cancellationToken)
    {
        if (treatment.IsValid == false || !PreBolusSplit.Applies(treatment))
            return await UpdateAsync(id, treatment, mode, cancellationToken);

        return await _store.EditAsync(id, async (stored, ct) =>
        {
            var written = await CreateAsync(
                [MealOver(treatment, stored, stored.Id)], splitPreBolus: true, WriteOrigin.Live, mode, ct);
            return new TreatmentEdit(TreatmentEcho.InSubmittedOrder(written).FirstOrDefault(), written.Rejected.Count == 0);
        }, cancellationToken);
    }

    /// <inheritdoc />
    /// <returns>The patched <see cref="Treatment"/>, or <see langword="null"/> if not found.</returns>
    public async Task<Treatment?> PatchTreatmentAsync(
        string id, JsonElement patchData, CancellationToken cancellationToken = default)
    {
        var began = Begin();
        Treatment? merged = null;
        var existing = await RefusingAsync(() => merged, () => _store.EditAsync(id, async (stored, ct) =>
        {
            ApplyJsonPatch(stored, patchData, _processing);
            merged = stored;
            (await _decomposer.EditBatchAsync([stored], WriteOrigin.Live, ct: ct)).ThrowIfRejected(0);
            return new TreatmentEdit(stored);
        }, cancellationToken));
        if (existing is null) return null;

        // The merged record carries the upsert key, which the wire would coerce to a different
        // identifier than the create returned; AAPS stores the identifier from every response and
        // every pushed record, so the response and the event carry the record as reads serve it.
        // The upsert key is a stored legacy id, so it resolves exactly, with no hash scan.
        // Uncancellable, since the edit has committed.
        var served = await _store.GetByIdAsync(existing.Id ?? id, CancellationToken.None);
        if (served is null)
        {
            _logger.LogWarning("Patched treatment {Id} did not read back under its upsert key", id);
            served = existing;
            served.Id = existing.Copies?.ServedId ?? existing.Id;
        }

        await AnnounceWrittenAsync(served, began);

        return served;
    }

    /// <summary>
    /// Announces an edited treatment, or its delete when the edit carried <c>isValid: false</c>, which
    /// stores it deleted.
    /// </summary>
    private async Task AnnounceWrittenAsync(Treatment written, long began)
    {
        if (written.IsValid == false)
        {
            await AnnounceInvalidatedAsync(written, began);
            return;
        }

        var told = await ServedAfterEditAsync(written);
        await TellClientsAsync(told, [], began);
        await SendUpstreamAsync(written, GroupsByRow(told), began);
    }

    /// <summary>
    /// What a client is told of the edited treatment <paramref name="written"/>. An edited temp basal is served by its
    /// own row and stays in its duplicate group wherever the edit moves it, so that group is always read.
    /// </summary>
    private async Task<ToldChanges> ServedAfterEditAsync(Treatment written)
    {
        if (_hiddenCopies is null || written is not { EventType: TreatmentTypes.TempBasal, RecordId: { } id })
            return new ToldChanges([new ServedChange(written, Created: false)]);

        var row = new StoredTreatmentRow(typeof(TempBasal), id);
        var stored = new StoredTreatment.Served(written, id)
        {
            Updated = true,
            Source = written.DataSource,
            NamedBy = row,
            UpdatedRows = [id],
        };
        var told = await ServedChangesAsync(
            [stored], [new ServedChange(written, Created: false)], LinkedCopies.None, new HashSet<StoredTreatmentRow> { row });
        return told with { Changes = [.. told.Changes.Select(change => change with { Created = false })] };
    }

    /// <summary>
    /// Merges <paramref name="patchData"/> into <paramref name="treatment"/>, moving it as
    /// <see cref="LegacyRetime"/> does on every path, and sanitizes the fields it names.
    /// </summary>
    /// <exception cref="UnreadablePatchException">
    /// The patch cannot be merged, or it names a <c>created_at</c> that leaves no time: a dose is never
    /// dated now by a patch that meant to move it.
    /// </exception>
    internal static void ApplyJsonPatch(
        Treatment treatment, JsonElement patchData, IDocumentProcessingService processing)
    {
        var originalId = treatment.Id;

        var fields = JsonMergePatch.NamesOf(patchData);
        if (!LegacyRetime.Change(treatment, fields, () => JsonMergePatch.ApplyClientPatch(treatment, patchData), processing))
            throw new UnreadablePatchException("The patch leaves created_at with no time.");
        processing.SanitizeNamed(treatment, fields);

        // A PATCH updates the record identified by the URL; it never changes identity. Restore the
        // upsert key even if the client echoed an _id in the body (AAPS sends the derived ObjectId,
        // which would otherwise defeat the re-key and duplicate the record).
        treatment.Id = originalId;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The only delete that removes the upstream copy (<see cref="ITreatmentUpstreamDeletion"/>): a bulk
    /// delete would send one request per record. A send of the treatment that overlaps any other delete removes
    /// the copy it left (<see cref="SendUpstreamAsync"/>).
    /// </remarks>
    public async Task<bool> DeleteTreatmentAsync(
        string id, CancellationToken cancellationToken = default)
    {
        if (await _store.DeleteAsync(id, findUpstreamCopies: true, cancellationToken) is not { } deletion)
            return false;

        if (deletion.Served is null)
            return true;

        await AnnounceDeletedAsync(deletion.Served);
        if (_upstreamDeletion is null)
            return true;

        var legacyIds = deletion.UpstreamLegacyIds.ToHashSet(StringComparer.Ordinal);
        // A send that upstream accepted after the delete asked, and that looked for its note before it was there.
        Guid[] rows = [.. RowsOf(deletion.Served)];
        if (_overlapping?.WasNotedLately(rows) == true && _upstreamDeletion.HasSentLately)
            legacyIds.UnionWith(await ReadDeletedSentAsync(rows));
        if (legacyIds.Count > 0)
            await _upstreamDeletion.DeleteUpstreamAsync(deletion.Served, legacyIds, CancellationToken.None);

        return true;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredArrival>> GetPumpSuspensionInputsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken cancellationToken = default) =>
        _decomposer.GetPumpSuspensionInputsAsync(from, storedAfter, count, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTime>> ReplayPumpSuspensionsAsync(
        IReadOnlyCollection<Guid> deviceEventIds, WriteOrigin origin,
        CancellationToken cancellationToken = default) =>
        _decomposer.ReplayPumpSuspensionsAsync(deviceEventIds, origin, cancellationToken);

    /// <inheritdoc />
    /// <returns>The number of treatments deleted.</returns>
    public async Task<long> DeleteTreatmentsAsync(
        string? find = null, CancellationToken cancellationToken = default)
    {
        // Field filters (eventType, enteredBy, …) don't survive the decomposer's coarse by-time
        // sweep — it would delete every record type in the window. Resolve the matching
        // treatments through the filtered read path instead and delete them individually, which
        // also removes correlated siblings (e.g. a meal bolus's carb) via LegacyId.
        if (FindQuery.Parse(find).HasFieldFilters)
            return await DeleteMatchingTreatmentsAsync(find, cancellationToken);

        return await _decomposer.BulkDeleteAsync(find, WriteOrigin.Live, cancellationToken);
    }

    private async Task<long> DeleteMatchingTreatmentsAsync(string? find, CancellationToken ct)
    {
        // A find that names isValid also reads deleted treatments, which are already gone.
        var matching = await _store.QueryAsync(
            new TreatmentQuery { Find = find, Count = int.MaxValue }, ct);

        long deleted = 0;
        foreach (var treatment in matching.Where(t => !string.IsNullOrEmpty(t.Id) && t.IsValid != false))
        {
            if (await _store.DeleteAsync(treatment.Id!, findUpstreamCopies: false, ct) is { } deletion)
            {
                deleted++;
                treatment.Copies = deletion.Served?.Copies;
                await AnnounceDeletedAsync(treatment);
            }
        }

        return deleted;
    }
}
