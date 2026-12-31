using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// Reconstructs legacy <see cref="Profile"/> records from V4 schedule data.
/// Queries therapy settings and correlated schedule repositories, then maps
/// them into the monolithic profile shape expected by V1/V3 API consumers.
/// </summary>
/// <remarks>
/// The newest document also serves the most recently written <see cref="RemoteControlRegistration"/>
/// (<see cref="RemoteControlAsync"/>), which is where a follower reads it. The stored reads
/// (<see cref="GetStoredProfileByIdAsync"/>, <see cref="GetStoredProfilesAsync"/>) leave it off, for the
/// paths that write back what they read.
/// </remarks>
public class ProfileProjectionService : IProfileProjectionService
{
    /// <summary>The units of a profile, or a store, stored without any: V4 holds glucose values in mg/dL.</summary>
    private const string MgdlUnits = "mg/dL";

    private readonly ITherapySettingsRepository _therapyRepo;
    private readonly IBasalScheduleRepository _basalRepo;
    private readonly ICarbRatioScheduleRepository _carbRatioRepo;
    private readonly ISensitivityScheduleRepository _sensitivityRepo;
    private readonly ITargetRangeScheduleRepository _targetRangeRepo;
    private readonly IRemoteControlRegistrationRepository _registrations;
    private readonly ITenantAccessor _tenant;

    public ProfileProjectionService(
        ITherapySettingsRepository therapyRepo,
        IBasalScheduleRepository basalRepo,
        ICarbRatioScheduleRepository carbRatioRepo,
        ISensitivityScheduleRepository sensitivityRepo,
        ITargetRangeScheduleRepository targetRangeRepo,
        IRemoteControlRegistrationRepository registrations,
        ITenantAccessor tenant)
    {
        _therapyRepo = therapyRepo;
        _basalRepo = basalRepo;
        _carbRatioRepo = carbRatioRepo;
        _sensitivityRepo = sensitivityRepo;
        _targetRangeRepo = targetRangeRepo;
        _registrations = registrations;
        _tenant = tenant;
    }

    /// <inheritdoc />
    public async Task<Profile?> GetCurrentProfileAsync(CancellationToken ct = default) =>
        (await GetProfilesAsync(count: 1, skip: 0, ct: ct)).FirstOrDefault();

    /// <inheritdoc />
    public Task<Profile?> GetProfileByIdAsync(string id, CancellationToken ct = default) =>
        GetProfileByIdAsync(id, withRemoteControl: true, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, Profile>> GetProfilesByIdAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default) =>
        GetProfilesByIdAsync(ids, withRemoteControl: true, ct);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, Profile>> GetStoredProfilesByIdAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default) =>
        GetProfilesByIdAsync(ids, withRemoteControl: false, ct);

    private async Task<IReadOnlyDictionary<string, Profile>> GetProfilesByIdAsync(
        IReadOnlyCollection<string> ids, bool withRemoteControl, CancellationToken ct)
    {
        var documentIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var rows = new Dictionary<string, IReadOnlyList<TherapySettings>>(StringComparer.Ordinal);
        foreach (var (id, resolved) in await ResolveStoredAsync(ids, ct))
        {
            documentIds[id] = resolved.DocumentId;
            if (resolved.Rows is not null)
                rows.TryAdd(resolved.DocumentId, resolved.Rows);
        }

        if (documentIds.Count == 0)
            return new Dictionary<string, Profile>(StringComparer.Ordinal);

        var unread = documentIds.Values.Distinct(StringComparer.Ordinal).Where(d => !rows.ContainsKey(d)).ToList();
        if (unread.Count > 0)
        {
            foreach (var (documentId, documentRows) in await _therapyRepo.GetDocumentRowsAsync(unread, ct))
                rows[documentId] = documentRows;
        }

        var documents = rows.Values.Where(r => r.Count > 0).ToList();
        if (documents.Count == 0)
            return new Dictionary<string, Profile>(StringComparer.Ordinal);

        var remoteControl = withRemoteControl ? await RemoteControlAsync(newestDocument: null, documents, ct) : null;
        var assembled = (await AssembleDocumentsAsync(documents, remoteControl, ct))
            .ToDictionary(p => p.Id!, StringComparer.Ordinal);
        return documentIds
            .Where(d => assembled.ContainsKey(d.Value))
            .ToDictionary(d => d.Key, d => assembled[d.Value], StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public Task<Profile?> GetStoredProfileByIdAsync(string id, CancellationToken ct = default) =>
        GetProfileByIdAsync(id, withRemoteControl: false, ct);

    private async Task<Profile?> GetProfileByIdAsync(string id, bool withRemoteControl, CancellationToken ct)
    {
        if ((await ResolveStoredAsync([id], ct)).GetValueOrDefault(id) is not { } resolved
            || (resolved.Rows ?? await _therapyRepo.GetDocumentRowsAsync(resolved.DocumentId, ct)) is not { Count: > 0 } rows)
            return null;

        var remoteControl = withRemoteControl ? await RemoteControlAsync(newestDocument: null, [rows], ct) : null;
        return (await AssembleDocumentsAsync([rows], remoteControl, ct))[0];
    }


    /// <inheritdoc />
    public Task<IReadOnlyList<StoredTombstone>> GetProfileTombstonesAsync(string id, CancellationToken ct = default) =>
        _therapyRepo.GetDocumentTombstonesAsync(id, ct);

    /// <inheritdoc />
    /// <remarks>
    /// The stored documents are resolved as <see cref="ResolveStoredAsync"/> does, and a deleted document is looked
    /// up (<see cref="ITherapySettingsRepository.GetServedDeletedDocumentIdsAsync"/>) for those no stored one answers to.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, string>> ResolveDocumentIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        var asked = ids.Distinct(StringComparer.Ordinal).ToList();
        var resolved = (await ResolveStoredAsync(asked, ct))
            .ToDictionary(r => r.Key, r => r.Value.DocumentId, StringComparer.Ordinal);

        var unresolved = asked.Where(id => !resolved.ContainsKey(id)).ToList();
        if (unresolved.Count > 0)
        {
            foreach (var (id, documentId) in await _therapyRepo.GetServedDeletedDocumentIdsAsync(unresolved, ct))
                resolved[id] = documentId;
        }

        return resolved;
    }

    /// <summary>
    /// The document an id names, with its rows when the resolution read them as that
    /// document's (the id is the document's own), so a caller that wants them does not read them again.
    /// </summary>
    private sealed record Resolved(string DocumentId, IReadOnlyList<TherapySettings>? Rows);

    /// <summary>
    /// The stored document each of <paramref name="ids"/> names (an id that names none is absent), settled for each id
    /// by the first of these that finds it, each read in a query of its own (the named rows and the id ranges take 200
    /// ids to a query): the document's own id, the legacy id of a row, the id of a row, the named row
    /// (<c>{document}:{store}</c>, tried only for an id with a colon), the uuid prefix a row's id is served as
    /// (<see cref="MongoObjectId.TryGetGuidPrefixRange"/>), and last the <see cref="MongoObjectId.Coerce"/> form of a
    /// document's id, so a stored ObjectId wins over a prefix or hash match.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, Resolved>> ResolveStoredAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var asked = ids.Distinct(StringComparer.Ordinal).ToList();
        var resolved = new Dictionary<string, Resolved>(StringComparer.Ordinal);
        if (asked.Count == 0)
            return resolved;

        var documents = await _therapyRepo.GetDocumentRowsAsync(asked, ct);
        foreach (var id in asked)
        {
            if (LegacyIdCase.Stored(id)! is var documentId && documents.TryGetValue(documentId, out var rows))
                resolved[id] = new Resolved(documentId, rows);
        }

        List<string> Unresolved() => [.. asked.Where(id => !resolved.ContainsKey(id))];

        if (Unresolved() is { Count: > 0 } named)
        {
            var byLegacyId = new Dictionary<string, TherapySettings>(StringComparer.Ordinal);
            foreach (var row in await _therapyRepo.GetByLegacyIdsAsync(named, ct))
                byLegacyId.TryAdd(row.LegacyId!, row);

            foreach (var id in named)
            {
                if (LegacyIdCase.LookupForms(id).Select(form => byLegacyId.GetValueOrDefault(form)).FirstOrDefault(row => row is not null) is { } row)
                    resolved[id] = new Resolved(TherapySettings.DocumentIdOf(row), null);
            }
        }

        if (Unresolved().Where(id => Guid.TryParse(id, out _)).ToList() is { Count: > 0 } guids)
        {
            var byId = (await _therapyRepo.GetByIdsAsync([.. guids.Select(Guid.Parse)], ct)).ToDictionary(row => row.Id);
            foreach (var id in guids)
            {
                if (byId.TryGetValue(Guid.Parse(id), out var row))
                    resolved[id] = new Resolved(TherapySettings.DocumentIdOf(row), null);
            }
        }

        if (Unresolved().Where(id => id.Contains(':')).ToList() is { Count: > 0 } keyed)
        {
            foreach (var (id, rows) in await _therapyRepo.GetNamedRowsAsync(keyed, ct))
            {
                resolved[id] = new Resolved(TherapySettings.DocumentIdOf(rows[0]), null);
            }
        }

        var served = new List<(string Id, Guid Low, Guid High)>();
        foreach (var id in Unresolved())
        {
            if (MongoObjectId.TryGetGuidPrefixRange(id, out var low, out var high))
                served.Add((id, low, high));
        }

        if (served.Count == 0)
            return resolved;

        var ranged = await _therapyRepo.GetByGuidRangesAsync(served, ct);
        foreach (var (id, row) in ranged)
            resolved[id] = new Resolved(TherapySettings.DocumentIdOf(row), null);

        if (served.Where(s => !ranged.ContainsKey(s.Id)).Select(s => s.Id).ToList() is { Count: > 0 } coercible)
        {
            var byServedForm = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var documentId in await _therapyRepo.GetDocumentIdsAsync(ct))
            {
                if (MongoObjectId.Coerce(documentId) is { } form)
                    byServedForm.TryAdd(form, documentId);
            }

            foreach (var id in coercible)
            {
                if (byServedForm.TryGetValue(id, out var documentId))
                    resolved[id] = new Resolved(documentId, null);
            }
        }

        return resolved;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Profile>> GetProfilesAsync(
        int count = 10, int skip = 0, bool descending = true, CancellationToken ct = default)
    {
        var documents = await _therapyRepo.GetDocumentsAsync(count, skip, descending, ct);
        if (documents.Count == 0)
            return [];

        var remoteControl = await RemoteControlAsync(skip == 0 && descending ? documents[0] : null, documents, ct);
        return await AssembleDocumentsAsync(documents, remoteControl, ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ProfileDocumentDate>> GetProfileDatesAsync(CancellationToken ct = default) =>
        _therapyRepo.GetDocumentDatesAsync(ct);

    /// <inheritdoc />
    public async Task<IEnumerable<Profile>> GetStoredProfilesAsync(
        int count = 10, int skip = 0, bool descending = true, CancellationToken ct = default)
    {
        var documents = await _therapyRepo.GetDocumentsAsync(count, skip, descending, ct);
        return documents.Count == 0 ? [] : await AssembleDocumentsAsync(documents, null, ct);
    }

    /// <summary>
    /// What the newest document serves of the remote-control registrations, and that document's id; null when
    /// none was ever written and none of <paramref name="documents"/> is a hand-entered profile, which as the
    /// newest serves an uploaded one's fields (<see cref="UploaderOf"/>). A caller that holds the newest document's rows passes them as
    /// <paramref name="newestDocument"/>, which spares the query that ranks the documents.
    /// </summary>
    /// <remarks>
    /// Only the newest document: a follower reads the fields off the document <c>/profile/current</c>
    /// serves, and an older one carrying them would read as a registration the uploader has replaced.
    /// The document is stamped modified no earlier than the registrations last changed, a delete included,
    /// so a follower revalidating it (<c>If-Modified-Since</c>) is not told a deleted token is current.
    /// The history read (<see cref="GetProfilesModifiedSinceAsync"/>) serves the documents as their rows
    /// stand, since a registration written alone moves no row it pages by; <c>/api/v3/lastModified</c>
    /// moves with a registration, and a v3 client refetches through a search or read by id.
    /// </remarks>
    private async Task<RemoteControlServed?> RemoteControlAsync(
        IReadOnlyList<TherapySettings>? newestDocument, IReadOnlyList<IReadOnlyList<TherapySettings>> documents,
        CancellationToken ct)
    {
        var changedAt = await _registrations.GetLastChangedAsync(ct);
        if (changedAt is null && !documents.Any(d => d.Any(IsHandEntered)))
            return null;

        var newest = newestDocument is { Count: > 0 }
            ? TherapySettings.DocumentIdOf(newestDocument[0])
            : await _therapyRepo.GetNewestDocumentIdAsync(ct);
        return newest is null
            ? null
            : new RemoteControlServed(newest, changedAt is null ? null : await _registrations.GetNewestAsync(ct), changedAt);
    }

    /// <summary>The newest document's id, the registration it serves (none once every one is deleted), and when they last changed, null when none was ever written.</summary>
    private sealed record RemoteControlServed(
        string DocumentId, RemoteControlRegistration? Registration, DateTime? ChangedAt);


    /// <inheritdoc />
    /// <remarks>
    /// A document is stamped by the newest of its rows, so it is found through whichever row moved:
    /// each of the five tables pages through its own history page, and every schedule row leads back
    /// to the settings it can be assembled into (<see cref="OwnersAsync"/>). Past the horizon, the
    /// earliest last millisecond among the tables whose page filled, a table holds rows not yet
    /// read, so only documents stamped at or before it are known to be complete. When none are, no
    /// document is stamped in (cursor, horizon] and the read resumes from the horizon. A deleted
    /// settings row re-sends its document's live stores at the delete's stamp, since the client knows
    /// the document by one identifier, or, when no store of it is live, a deleted document with
    /// <c>isValid: false</c>. A schedule row, live or deleted, leads to the live settings that
    /// own it (<see cref="ScheduleOwnership"/>), and a deleted one re-sends only the document it
    /// belonged to, at its stamp.
    /// <para>
    /// A row written on its own through the V4 API also serves stores read from other documents
    /// (<see cref="JoinedStoresAsync"/>), and is stamped by those rows and their schedules too, and
    /// its default may be read off other documents. A schedule write leads on to the documents
    /// joining a store from the one it was found through (<see cref="ProfileStoreTimeline.JoinersOf"/>),
    /// whose own stamp it raises. A settings row's write leads on to every document whose stores or
    /// default it can change (<see cref="ProfileStoreTimeline.DependentsOf"/>), re-sent stamped by
    /// that write, since what changed them (a deleted source, a document replacing the store set, a
    /// newer document or a moved <see cref="TherapySettings.IsDefault"/> flag taking the default
    /// over) is not a row they serve; a delete's are read off the timeline with the page's deleted
    /// rows put back, as it stood before them. Either way a document is stamped by a write it is found
    /// through, so one stamped past the horizon is found again by the read that resumes from it.
    /// </para>
    /// <para>
    /// A row moved to another time is found at its new one, and the documents that depended on it at
    /// its old one are stamped by the move (<see cref="ProfileMoveStamper"/>). An upload of several
    /// rows after the newest re-sends the document that was the newest before it when its default as
    /// the newest differs from the one it reads now, through the dependents of the row written just
    /// after it (<see cref="ProfileStoreTimeline.DependentsOf"/>).
    /// </para>
    /// </remarks>
    public async Task<ModifiedSincePage<Profile>> GetProfilesModifiedSinceAsync(
        long cursorMills, int limit, CancellationToken ct = default)
    {
        var cursor = cursorMills;
        using var committed = HistoryHorizon.Share();

        while (true)
        {
            var settingsPage = await _therapyRepo.GetModifiedSinceAsync(cursor, limit, ct);
            var basal = await _basalRepo.GetModifiedSinceAsync(cursor, limit, ct);
            var carbRatio = await _carbRatioRepo.GetModifiedSinceAsync(cursor, limit, ct);
            var sensitivity = await _sensitivityRepo.GetModifiedSinceAsync(cursor, limit, ct);
            var targetRange = await _targetRangeRepo.GetModifiedSinceAsync(cursor, limit, ct);

            var horizon = Horizon(
                limit,
                Records(settingsPage),
                Records(basal),
                Records(carbRatio),
                Records(sensitivity),
                Records(targetRange));
            List<IV4Record> schedules =
            [
                .. Records(basal), .. Records(carbRatio), .. Records(sensitivity), .. Records(targetRange),
            ];

            var owners = await OwnersAsync(schedules, ct);
            List<IV4Record> deletedSchedules =
            [
                .. Deleted(basal), .. Deleted(carbRatio), .. Deleted(sensitivity), .. Deleted(targetRange),
            ];
            var candidates = new Dictionary<Guid, HistoryRecord<TherapySettings>>();
            foreach (var settings in settingsPage)
                candidates.TryAdd(settings.Record.Id, settings);
            foreach (var settings in owners)
                candidates.TryAdd(settings.Id, new HistoryRecord<TherapySettings>(settings, Deleted: false));

            var grouped = candidates.Values
                .GroupBy(c => TherapySettings.DocumentIdOf(c.Record), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            var storeIndex = await _therapyRepo.GetStoreIndexAsync(ct);
            var timeline = ProfileStoreTimeline.From(storeIndex);
            var resent = ResentDependents(settingsPage, storeIndex, timeline);
            var keys = new HashSet<string>(grouped.Keys, StringComparer.Ordinal);
            keys.UnionWith(resent.Keys);
            if (timeline.HasRowsWrittenThroughV4)
            {
                keys.UnionWith(owners.Select(TherapySettings.DocumentIdOf).Distinct(StringComparer.Ordinal)
                    .SelectMany(timeline.JoinersOf).ToList());
            }

            var liveRows = await _therapyRepo.GetDocumentRowsAsync(keys.ToList(), ct);

            var documents = new List<(string Key, IReadOnlyList<TherapySettings> Rows, bool Live, long? ResentAt)>();
            foreach (var key in keys)
            {
                var own = grouped.GetValueOrDefault(key) ?? [];
                if (liveRows.TryGetValue(key, out var live) && live.Count > 0)
                {
                    var resentAt = own.Where(c => c.Deleted).Select(c => (long?)Stamp(c.Record))
                        .Concat(deletedSchedules.Where(s => live.Any(row => ScheduleOwnership.Pairs(row, s)))
                            .Select(s => (long?)Stamp(s)))
                        .Append(resent.TryGetValue(key, out var stamp) ? (long?)stamp : null)
                        .Max();
                    documents.Add((key, live, true, resentAt));
                }
                else if (own.Count > 0)
                {
                    documents.Add((key, own.Select(c => c.Record).ToList(), false, null));
                }
            }

            var profiles = await AssembleDocumentsAsync(documents.Select(d => d.Rows).ToList(), timeline, null, ct);
            var stamped = new Dictionary<string, Profile>(StringComparer.Ordinal);
            foreach (var (document, profile) in documents.Zip(profiles))
            {
                if (document.Live)
                    profile.SrvModified = Math.Max(profile.SrvModified ?? 0, document.ResentAt ?? 0);
                else
                    profile.IsValid = false;

                // A document is assembled from its live rows, which the history reads did not cut.
                if (profile.SrvModified is { } modified
                    && modified > cursor
                    && (horizon is null || modified <= horizon)
                    && committed.Admits(modified))
                    stamped[document.Key] = profile;
            }

            if (stamped.Count == 0)
            {
                if (horizon is null)
                    return new ModifiedSincePage<Profile>([], null);

                cursor = horizon.Value;
                continue;
            }

            var ordered = stamped
                .OrderBy(p => p.Value.SrvModified)
                .ThenBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => p.Value)
                .ToList();

            // Documents of one stamp stay together, since the cursor cannot stop between them.
            var repeated = ProfileStoreLimits.RepeatedEntries(ordered);
            var page = new List<Profile>();
            foreach (var together in ordered.GroupBy(p => p.SrvModified))
            {
                if (page.Count > 0 && (page.Count >= limit
                    || repeated[page.Count + together.Count() - 1] > ProfileStoreLimits.MaxRepeatedEntries))
                    break;
                page.AddRange(together);
            }

            ProfileStoreLimits.CheckRepeated(page);

            return new ModifiedSincePage<Profile>(page, page[^1].SrvModified);
        }
    }

    /// <summary>
    /// The live documents a settings row of the history <paramref name="page"/> changes without
    /// writing them (<see cref="ProfileStoreTimeline.DependentsOf"/>), each with the newest stamp of
    /// the rows that do. A deleted row's are read off the timeline with the page's deleted rows put
    /// back, which is how it stood when they were deleted as far as the documents still live are
    /// concerned: a document that joined a deleted row from behind another deleted row is re-sent
    /// by that one.
    /// </summary>
    /// <remarks>
    /// A dependent is re-sent whether or not the write changed what it reads. The page holds the row as
    /// it stands, not as it stood before the write, so the two cannot be told apart here: a repeat
    /// leaves a client with the copy it has, and a dependent held back could leave it with a wrong one.
    /// </remarks>
    private static Dictionary<string, long> ResentDependents(
        IReadOnlyList<HistoryRecord<TherapySettings>> page,
        IReadOnlyList<ProfileStoreRow> storeIndex,
        ProfileStoreTimeline timeline)
    {
        var resent = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!timeline.HasRowsWrittenThroughV4)
            return resent;

        var deleted = page.Where(r => r.Deleted).Select(r => StoreRow(r.Record)).ToList();
        var beforeDeletes = deleted.Count == 0 ? timeline : ProfileStoreTimeline.From([.. storeIndex, .. deleted]);

        foreach (var (settings, isDeleted) in page)
        {
            var stamp = Stamp(settings);
            var read = isDeleted ? beforeDeletes : timeline;
            foreach (var dependent in read.DependentsOf(TherapySettings.DocumentIdOf(settings)))
            {
                if (timeline.Contains(dependent))
                    resent[dependent] = Math.Max(resent.GetValueOrDefault(dependent, long.MinValue), stamp);
            }
        }

        return resent;
    }

    private static IEnumerable<IV4Record> Deleted<T>(IReadOnlyList<HistoryRecord<T>> page)
        where T : IV4Record =>
        page.Where(r => r.Deleted).Select(r => (IV4Record)r.Record);

    private static IReadOnlyList<IV4Record> Records<T>(IReadOnlyList<HistoryRecord<T>> page)
        where T : IV4Record =>
        page.Select(r => (IV4Record)r.Record).ToList();

    /// <summary>
    /// The earliest last millisecond among the <paramref name="pages"/> that came back full, or
    /// <c>null</c> when every table was read to its end.
    /// </summary>
    private static long? Horizon(int limit, params IReadOnlyList<IV4Record>[] pages) =>
        pages
            .Where(page => page.Count >= limit)
            .Select(page => (long?)Stamp(page[^1]))
            .Min();

    private static long Stamp(IV4Record record) =>
        record.ModifiedAt.ToMills();

    /// <summary>
    /// Every settings record <see cref="SchedulesForAsync{TRecord}"/> could pair with one of
    /// <paramref name="schedules"/>: the same correlation and store name, the same legacy id, or,
    /// for settings without a correlation id, the same store name. A superset is harmless, since
    /// each candidate is assembled and judged by its own stamp.
    /// </summary>
    private async Task<List<TherapySettings>> OwnersAsync(
        IReadOnlyList<IV4Record> schedules, CancellationToken ct)
    {
        var namesByCorrelation = schedules
            .Where(s => s.CorrelationId is not null)
            .GroupBy(s => s.CorrelationId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(s => ((IProfileScoped)s).ProfileName).ToHashSet());

        var owners = (await _therapyRepo.GetByCorrelationIdsAsync(namesByCorrelation.Keys, ct))
            .Where(t => t.CorrelationId is { } id && namesByCorrelation[id].Contains(t.ProfileName))
            .ToList();

        owners.AddRange(await _therapyRepo.GetByLegacyIdsAsync(
            schedules.Select(s => s.LegacyId).Where(id => !string.IsNullOrEmpty(id)).Select(id => id!), ct));

        owners.AddRange((await _therapyRepo.GetByProfileNamesAsync(
                schedules.Select(s => ((IProfileScoped)s).ProfileName), ct))
            .Where(t => t.CorrelationId is null));

        return owners;
    }

    /// <inheritdoc />
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout holds a profile only as an uploaded document, so a tenant with schedules
    /// and none is a state it cannot be in. The document is assembled from the schedules the therapy resolvers
    /// read, one store per profile name that has basal, carb ratio and sensitivity schedules (a target range is
    /// optional), through <see cref="AssembleDocument"/> as settings rows holding no value of their own. Nothing
    /// is stored. Its id is derived from the tenant, it is stamped by the newest of the schedules, and its default
    /// is <see cref="ProfileStoreTimeline.ImplicitDefault"/> when held, else the store of the newest schedule.
    /// </remarks>
    public async Task<Profile?> GetProjectedProfileAsync(CancellationToken ct = default)
    {
        if (await _therapyRepo.GetNewestDocumentIdAsync(ct) is not null)
            return null;

        var names = (await Task.WhenAll(
                _basalRepo.GetProfileNamesAsync(ct),
                _carbRatioRepo.GetProfileNamesAsync(ct),
                _sensitivityRepo.GetProfileNamesAsync(ct),
                _targetRangeRepo.GetProfileNamesAsync(ct)))
            .SelectMany(n => n)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (names.Count == 0)
            return null;

        var stores = names.Select(name => new TherapySettings { ProfileName = name }).ToList();
        var schedules = await PageSchedulesForAsync(stores, ct);

        var id = MongoObjectId.Coerce($"profile-projection:{_tenant.TenantId}");
        var held = new List<TherapySettings>();
        foreach (var settings in stores)
        {
            var basal = schedules.Basal.GetValueOrDefault(settings);
            var carbRatio = schedules.CarbRatio.GetValueOrDefault(settings);
            var sensitivity = schedules.Sensitivity.GetValueOrDefault(settings);
            if (basal is null || carbRatio is null || sensitivity is null)
                continue;

            var found = new IV4Record?[] { basal, carbRatio, sensitivity, schedules.TargetRange.GetValueOrDefault(settings) }
                .OfType<IV4Record>()
                .ToList();
            settings.LegacyId = id;
            settings.Timestamp = found.Max(r => r.Timestamp);
            settings.CreatedAt = found.Min(r => r.CreatedAt);
            held.Add(settings);
        }

        if (held.Count == 0)
            return null;

        var timeline = ProfileStoreTimeline.From([.. held.Select(StoreRow)]);
        var profile = AssembleDocument(held, [], schedules, timeline, remoteControl: null);
        foreach (var store in profile.Store.Values)
            store.Delay = null;

        return profile;
    }

    /// <inheritdoc />
    public Task<long> CountProfilesAsync(string? find = null, CancellationToken ct = default) =>
        _therapyRepo.CountDocumentsAsync(ct);

    /// <summary>
    /// One legacy profile document per entry of <paramref name="documents"/>, with a store per row,
    /// reading each schedule kind for every row at once (<see cref="SchedulesForAsync{TRecord}"/>), and
    /// <paramref name="remoteControl"/> on its document (<see cref="AssembleDocument"/>).
    /// </summary>
    /// <remarks>
    /// A document names the store <see cref="Resolvers.ProfileStoreTimeline"/> reads as its default, so
    /// v1 and v3 agree with every therapy resolver. A document that does not hold that store (a row
    /// written on its own through the V4 API, which keeps the default of the document before it) or
    /// that is not in the tenant's timeline (a deleted one) names the default it reads on its own. It
    /// reads its document-level fields off its first store's row. Its
    /// <c>startDate</c> is the stored one only where its versions start there (a row decomposed before
    /// <c>startDate</c> led may record another), so a client that saves it back does not move them.
    /// A row written on its own through the V4 API also serves the other stores the profile store
    /// held when it was written (<see cref="JoinedStoresAsync"/>), as the whole document Nightscout
    /// keeps for each upload would; a client that saves such a document back stores them in it, as
    /// saving a Nightscout document back would, and it then replaces the store set.
    /// </remarks>
    private async Task<List<Profile>> AssembleDocumentsAsync(
        IReadOnlyList<IReadOnlyList<TherapySettings>> documents,
        RemoteControlServed? remoteControl,
        CancellationToken ct)
    {
        if (documents.Any(WrittenThroughV4))
            return await AssembleDocumentsAsync(
                documents, ProfileStoreTimeline.From(await _therapyRepo.GetStoreIndexAsync(ct)), remoteControl, ct);

        var schedules = PageSchedulesForAsync(documents.SelectMany(d => d).ToList(), ct);
        var storeIndex = _therapyRepo.GetStoreIndexAsync(ct);

        await Task.WhenAll(schedules, storeIndex);

        var timeline = ProfileStoreTimeline.From(storeIndex.Result);
        return documents
            .Select(d => AssembleDocument(d, [], schedules.Result, timeline, ServedOn(d, remoteControl)))
            .ToList();
    }

    /// <summary>
    /// <see cref="AssembleDocumentsAsync(IReadOnlyList{IReadOnlyList{TherapySettings}}, RemoteControlServed?, CancellationToken)"/>
    /// against a <paramref name="timeline"/> already read, reading the schedules of the joined stores'
    /// rows in the same round as the documents' own.
    /// </summary>
    private async Task<List<Profile>> AssembleDocumentsAsync(
        IReadOnlyList<IReadOnlyList<TherapySettings>> documents,
        ProfileStoreTimeline timeline,
        RemoteControlServed? remoteControl,
        CancellationToken ct)
    {
        var joined = await JoinedStoresAsync(documents, timeline, ct);
        var rows = documents.SelectMany(d => d)
            .Concat(joined.SelectMany(j => j))
            .Distinct(ReferenceEqualityComparer.Instance)
            .Cast<TherapySettings>()
            .ToList();
        var schedules = await PageSchedulesForAsync(rows, ct);

        var assembled = new Dictionary<TherapySettings, (ProfileData Data, long Modified)>(ReferenceEqualityComparer.Instance);
        return documents
            .Select((d, i) => AssembleDocument(d, joined[i], schedules, timeline, ServedOn(d, remoteControl), assembled))
            .ToList();
    }

    /// <summary><paramref name="remoteControl"/> when <paramref name="rows"/> are the document it is served on.</summary>
    private static RemoteControlServed? ServedOn(IReadOnlyList<TherapySettings> rows, RemoteControlServed? remoteControl) =>
        remoteControl is { } served && TherapySettings.DocumentIdOf(rows[0]) == served.DocumentId ? served : null;

    /// <summary>Whether <paramref name="rows"/> are a row written on its own through the V4 API.</summary>
    private static bool WrittenThroughV4(IReadOnlyList<TherapySettings> rows) =>
        rows.Count > 0 && rows.All(r => r.LegacyId is null);

    private async Task<PageSchedules> PageSchedulesForAsync(IReadOnlyList<TherapySettings> rows, CancellationToken ct)
    {
        var basal = SchedulesForAsync(_basalRepo, rows, ct);
        var carbRatio = SchedulesForAsync(_carbRatioRepo, rows, ct);
        var sensitivity = SchedulesForAsync(_sensitivityRepo, rows, ct);
        var targetRange = SchedulesForAsync(_targetRangeRepo, rows, ct);

        await Task.WhenAll(basal, carbRatio, sensitivity, targetRange);

        return new PageSchedules(basal.Result, carbRatio.Result, sensitivity.Result, targetRange.Result);
    }

    /// <summary>
    /// For each of <paramref name="documents"/> that is a row written on its own through the V4 API,
    /// the rows of the other stores the profile store held while it was in force, each read from the
    /// document <see cref="ProfileStoreTimeline.JoinedStoresOf"/> names. Empty for a document
    /// decomposed from a legacy profile document, which carries all of its stores, and for one not in
    /// the timeline (a deleted one). A source document on the page lends its own row instances; the
    /// rest are read in at most one query, whatever the number of documents.
    /// </summary>
    private async Task<IReadOnlyList<TherapySettings>[]> JoinedStoresAsync(
        IReadOnlyList<IReadOnlyList<TherapySettings>> documents,
        ProfileStoreTimeline timeline,
        CancellationToken ct)
    {
        var joined = new IReadOnlyList<TherapySettings>[documents.Count];
        var wanted = new List<(int Document, string Store, string From)>();
        for (var i = 0; i < documents.Count; i++)
        {
            joined[i] = [];
            if (!WrittenThroughV4(documents[i]))
                continue;

            foreach (var (store, from) in timeline.JoinedStoresOf(TherapySettings.DocumentIdOf(documents[i][0])))
                wanted.Add((i, store, from));
        }

        if (wanted.Count == 0)
            return joined;

        var onPage = new Dictionary<string, IReadOnlyList<TherapySettings>>(StringComparer.Ordinal);
        foreach (var rows in documents.Where(d => d.Count > 0))
            onPage.TryAdd(TherapySettings.DocumentIdOf(rows[0]), rows);

        var missing = wanted.Select(w => w.From).Where(f => !onPage.ContainsKey(f)).Distinct().ToList();
        if (missing.Count > 0)
        {
            foreach (var (id, rows) in await _therapyRepo.GetDocumentRowsAsync(missing, ct))
                onPage.TryAdd(id, rows);
        }

        foreach (var group in wanted.GroupBy(w => w.Document))
        {
            joined[group.Key] = group
                .Select(w => onPage.GetValueOrDefault(w.From)?.FirstOrDefault(r => r.ProfileName == w.Store))
                .OfType<TherapySettings>()
                .OrderBy(r => r.ProfileName, StringComparer.Ordinal)
                .ToList();
        }

        return joined;
    }

    /// <param name="rows">The document's own rows, which its document-level fields come from.</param>
    /// <param name="joined">
    /// The rows of the stores it serves without holding them (<see cref="JoinedStoresAsync"/>). They
    /// and their schedules stamp it as its own do, since they change what it serves, and each is
    /// served in its own units: a row stored without them holds mg/dL values, which the document's
    /// units, read off another row, may not be.
    /// </param>
    /// <param name="schedules">The schedules of the page the rows are on, keyed by the row instance.</param>
    /// <param name="timeline">Which store each time of the document reads as its default.</param>
    /// <param name="remoteControl">The registration served with the newest document; null for any other.</param>
    /// <param name="assembled">
    /// The joined stores built so far, which the documents of a page share: each is the same in every document
    /// that joins its row, and nothing changes a served store.
    /// </param>
    /// <remarks>
    /// <para>
    /// An own store keeps the units it was stored with. A document's own rows come from one upload,
    /// whose units the decomposer gives every store that has none, so one stored without units came
    /// without any in a document without any, and is served as it was uploaded. A row written on its
    /// own through the V4 API is its document's only own row, whose units the document reads.
    /// </para>
    /// <para>
    /// The registration is served unless the document carries the fields itself from an upload newer
    /// than the registration (<see cref="ProfileUploaderFields.RemoteControlWrittenAtKey"/>; one stored
    /// before that stamp counts as older): whichever was written last is served.
    /// </para>
    /// </remarks>
    private static Profile AssembleDocument(
        IReadOnlyList<TherapySettings> rows,
        IReadOnlyList<TherapySettings> joined,
        PageSchedules schedules,
        ProfileStoreTimeline timeline,
        RemoteControlServed? remoteControl,
        Dictionary<TherapySettings, (ProfileData Data, long Modified)>? assembled = null)
    {
        var ordered = TherapySettings.HeadFirst(rows, r => (r.IsDefault, r.Timestamp, r.ProfileName)).ToList();
        var head = ordered[0];

        var store = new Dictionary<string, ProfileData>();
        var srvModified = long.MinValue;
        foreach (var settings in ordered)
        {
            var (data, modified) = AssembleStore(settings, settings.Units, schedules);
            store[settings.ProfileName] = data;
            srvModified = Math.Max(srvModified, modified);
        }

        foreach (var settings in joined)
        {
            if (assembled is null || !assembled.TryGetValue(settings, out var built))
            {
                built = AssembleStore(settings, settings.Units ?? MgdlUnits, schedules);
                assembled?.Add(settings, built);
            }

            var (data, modified) = built;
            if (store.TryAdd(settings.ProfileName, data))
                srvModified = Math.Max(srvModified, modified);
        }

        var uploader = remoteControl is null ? head : UploaderOf(head, joined);
        var id = TherapySettings.DocumentIdOf(head);
        var defaultProfile = ServedDefaultProfile(id, rows, store, timeline);

        var profile = new Profile
        {
            Id = id,
            DefaultProfile = defaultProfile,
            StartDate = UploaderTimestamp.ParseUtcDateTime(head.StartDate) == head.Timestamp
                ? head.StartDate
                : IsoTimestamp.Format(head.Timestamp),
            Mills = head.Mills,
            SrvModified = srvModified,
            Units = head.Units ?? MgdlUnits,
            EnteredBy = head.EnteredBy,
            LoopSettings = uploader.LoopSettings,
            IsAPNSProduction = uploader.IsAPNSProduction,
            App = head.App,
            UtcOffset = head.UtcOffset,
            IsExternallyManaged = head.IsExternallyManaged,
            Store = store,
        };
        ProfileUploaderFields.Restore(profile, uploader.AdditionalProperties);
        if (!ReferenceEquals(uploader, head))
            (profile.Date, profile.NsClientId) = (null, null);

        if (ProfileUploaderFields.CreatedAtOf(head.AdditionalProperties) is { } uploadedAt)
            profile.CreatedAt = uploadedAt;
        else
            profile.FillCreatedAt(head.CreatedAt);

        if (remoteControl is null)
            return profile;

        if (remoteControl.Registration is { } registration
            && (!ProfileUploaderFields.CarriesRemoteControl(profile)
                || ProfileUploaderFields.RemoteControlWrittenAt(uploader.AdditionalProperties) is not { } writtenAt
                || registration.ModifiedAt.ToMills() >= writtenAt))
            ProfileUploaderFields.Overlay(profile, registration);

        if (remoteControl.ChangedAt is { } changedAt)
            profile.SrvModified = Math.Max(profile.SrvModified ?? long.MinValue, changedAt.ToMills());
        return profile;
    }

    /// <summary>
    /// The row a document's uploader fields (the Loop settings and what a caregiver app sends remote commands
    /// with) are served from: its own, or, for a profile entered by hand, the newest row that an app uploaded
    /// among the <paramref name="joined"/> stores. A caregiver app reads them off the newest document only, so a
    /// hand-entered profile saved after an upload would otherwise end its remote control until the next upload.
    /// </summary>
    /// <remarks>Only for the newest document as it is served; a stored read holds what the document was stored with.</remarks>
    private static TherapySettings UploaderOf(TherapySettings head, IReadOnlyList<TherapySettings> joined) =>
        IsHandEntered(head)
            ? joined.Where(j => j.LegacyId is not null).MaxBy(j => j.Timestamp) ?? head
            : head;

    private static bool IsHandEntered(TherapySettings settings) => settings.DataSource == DataSources.ManualEntry;

    /// <summary>
    /// The <c>defaultProfile</c> a document is served with: the one it was stored with when that names
    /// no store it holds, as Nightscout serves a document as stored, unless the tenant has since chosen a
    /// default. Otherwise the store in force. That store, read by the therapy resolvers, is a separate
    /// choice (<see cref="ProfileStoreTimeline"/>) and never reads this value.
    /// </summary>
    private static string ServedDefaultProfile(
        string id,
        IReadOnlyList<TherapySettings> rows,
        Dictionary<string, ProfileData> store,
        ProfileStoreTimeline timeline)
    {
        var own = ProfileStoreTimeline.From(rows.Select(StoreRow).ToList());
        var read = timeline.Contains(id) ? timeline : own;
        var stored = rows.Where(r => r.LegacyId is not null).Select(r => r.DocumentDefaultProfile).FirstOrDefault(d => d is not null);
        if (stored is not null && !store.ContainsKey(stored) && !read.DocumentDefaultIsChosen(id))
            return stored;

        return read.DocumentDefaultOf(id) is { } inForce && store.ContainsKey(inForce)
            ? inForce
            : own.DocumentDefaultOf(id)!;
    }

    private static ProfileStoreRow StoreRow(TherapySettings settings) =>
        new(
            TherapySettings.DocumentIdOf(settings), settings.LegacyId is not null, settings.ProfileName,
            settings.Timestamp, settings.IsDefault, settings.DocumentDefaultProfile);

    /// <summary>
    /// The store <paramref name="settings"/> and its schedule siblings make, served in
    /// <paramref name="units"/>, and the newest write stamp among them.
    /// </summary>
    private static (ProfileData Data, long Modified) AssembleStore(
        TherapySettings settings, string? units, PageSchedules schedules)
    {
        var basal = schedules.Basal.GetValueOrDefault(settings);
        var carbRatio = schedules.CarbRatio.GetValueOrDefault(settings);
        var sensitivity = schedules.Sensitivity.GetValueOrDefault(settings);
        var targetRange = schedules.TargetRange.GetValueOrDefault(settings);

        var profileData = new ProfileData
        {
            Dia = settings.Dia > 0 ? settings.Dia : null,
            CarbsHr = settings.CarbsHr,
            Delay = settings.Delay,
            Timezone = settings.Timezone,
            Units = units,
            PerGIValues = settings.PerGIValues,
            CarbsHrHigh = settings.CarbsHrHigh,
            CarbsHrMedium = settings.CarbsHrMedium,
            CarbsHrLow = settings.CarbsHrLow,
            DelayHigh = settings.DelayHigh,
            DelayMedium = settings.DelayMedium,
            DelayLow = settings.DelayLow,
            Basal = MapScheduleEntries(basal?.Entries),
            CarbRatio = MapScheduleEntries(carbRatio?.Entries),
            Sens = MapScheduleEntries(sensitivity?.Entries, units),
            TargetLow = MapTargetLow(targetRange?.Entries, units),
            TargetHigh = MapTargetHigh(targetRange?.Entries, units),
        };

        var modified = new IV4Record?[] { settings, basal, carbRatio, sensitivity, targetRange }
            .OfType<IV4Record>()
            .Max(Stamp);

        return (profileData, modified);
    }

    /// <summary>Each kind's schedule per settings row of a page, keyed by the row instance.</summary>
    private sealed record PageSchedules(
        IReadOnlyDictionary<TherapySettings, BasalSchedule> Basal,
        IReadOnlyDictionary<TherapySettings, CarbRatioSchedule> CarbRatio,
        IReadOnlyDictionary<TherapySettings, SensitivitySchedule> Sensitivity,
        IReadOnlyDictionary<TherapySettings, TargetRangeSchedule> TargetRange);

    /// <summary>
    /// The one schedule of its kind belonging to each of <paramref name="rows"/> that has one: the
    /// correlated sibling when the settings record carries a correlation id, otherwise the newest row
    /// filed under the profile name, otherwise the row stored under the legacy id every sibling in the
    /// group shares. At most one query per rule, whatever the number of rows.
    /// </summary>
    /// <remarks>
    /// The pairing rule is <see cref="ScheduleOwnership"/>. Without the legacy-id step a schedule the
    /// correlation id does not reach (the siblings are written in separate transactions, so a group
    /// can be read mid-convergence) leaves
    /// an AID consumer of v1/v3 profile with an empty basal schedule rather than an error.
    /// </remarks>
    private static async Task<Dictionary<TherapySettings, TRecord>> SchedulesForAsync<TRecord>(
        IProfileScopedRepository<TRecord> repository,
        IReadOnlyList<TherapySettings> rows,
        CancellationToken ct)
        where TRecord : class, IV4Record, IProfileScoped
    {
        var correlated = (await repository.GetByCorrelationIdsAsync(
                rows.Select(r => r.CorrelationId).OfType<Guid>(), ct))
            .ToLookup(s => s.CorrelationId);
        var newest = (await repository.GetNewestByProfileNamesAsync(
                rows.Where(r => r.CorrelationId is null).Select(r => r.ProfileName), ct))
            .ToDictionary(s => s.ProfileName, StringComparer.Ordinal);

        var found = new Dictionary<TherapySettings, TRecord>(ReferenceEqualityComparer.Instance);
        var unmatched = new List<TherapySettings>();
        foreach (var settings in rows)
        {
            var schedule = settings.CorrelationId is { } correlationId
                ? correlated[correlationId].FirstOrDefault(s => ScheduleOwnership.PairsByKey(settings, s))
                : newest.GetValueOrDefault(settings.ProfileName);

            if (schedule is not null)
                found[settings] = schedule;
            else if (!string.IsNullOrEmpty(settings.LegacyId))
                unmatched.Add(settings);
        }

        if (unmatched.Count == 0)
            return found;

        var byLegacyId = new Dictionary<string, TRecord>(StringComparer.Ordinal);
        foreach (var candidate in await repository.GetByLegacyIdsAsync(unmatched.Select(s => s.LegacyId!), ct))
            byLegacyId.TryAdd(candidate.LegacyId!, candidate);

        foreach (var settings in unmatched)
        {
            if (byLegacyId.TryGetValue(settings.LegacyId!, out var candidate)
                && ScheduleOwnership.PairsByLegacyId(settings, candidate))
                found[settings] = candidate;
        }

        return found;
    }

    /// <param name="entries">
    /// The V4 schedule's entries; <c>null</c> or empty maps to an empty schedule.
    /// </param>
    /// <param name="glucoseUnits">
    /// The profile's glucose units, for the one schedule (ISF) whose values are mg/dL per unit in V4 but
    /// display units in the legacy document. Left <c>null</c> for basal and carb ratio, which are not
    /// glucose-unit-dependent.
    /// </param>
    private static List<TimeValue> MapScheduleEntries(List<ScheduleEntry>? entries, string? glucoseUnits = null)
    {
        if (entries is null or { Count: 0 })
            return [];

        return entries.Select(e => new TimeValue
        {
            Time = e.Time,
            Value = ProfileDecomposer.FromMgdl(e.Value, glucoseUnits),
            TimeAsSeconds = e.TimeAsSeconds,
        }).ToList();
    }

    private static List<TimeValue> MapTargetLow(List<TargetRangeEntry>? entries, string? glucoseUnits)
    {
        if (entries is null or { Count: 0 })
            return [];

        return entries.Select(e => new TimeValue
        {
            Time = e.Time,
            Value = ProfileDecomposer.FromMgdl(e.Low, glucoseUnits),
            TimeAsSeconds = e.TimeAsSeconds,
        }).ToList();
    }

    private static List<TimeValue> MapTargetHigh(List<TargetRangeEntry>? entries, string? glucoseUnits)
    {
        if (entries is null or { Count: 0 })
            return [];

        return entries.Select(e => new TimeValue
        {
            Time = e.Time,
            Value = ProfileDecomposer.FromMgdl(e.High, glucoseUnits),
            TimeAsSeconds = e.TimeAsSeconds,
        }).ToList();
    }
}
