using System.Text.Json;
using System.Text.RegularExpressions;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

using V4Models = Nocturne.Core.Models.V4;
using StoredRows = System.Collections.Generic.IReadOnlyDictionary<string, System.Collections.Generic.IReadOnlyList<Nocturne.Core.Models.V4.TherapySettings>>;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Decomposes legacy <see cref="Profile"/> records into five v4 granular models per named store entry:
/// <see cref="V4Models.TherapySettings"/>, <see cref="V4Models.BasalSchedule"/>,
/// <see cref="V4Models.CarbRatioSchedule"/>, <see cref="V4Models.SensitivitySchedule"/>, and
/// <see cref="V4Models.TargetRangeSchedule"/>.
/// Iterates through the <see cref="Profile.Store"/> dictionary and uses a composite
/// <c>LegacyId</c> of the form <c>"{profileId}:{storeName}"</c> for idempotent upserts, one
/// create-or-update round per table for the whole batch.
/// </summary>
/// <seealso cref="IProfileDecomposer"/>
public class ProfileDecomposer : DecomposerBase, IProfileDecomposer
{
    private readonly ITherapySettingsRepository _therapySettingsRepo;
    private readonly IBasalScheduleRepository _basalScheduleRepo;
    private readonly ICarbRatioScheduleRepository _carbRatioScheduleRepo;
    private readonly ISensitivityScheduleRepository _sensitivityScheduleRepo;
    private readonly ITargetRangeScheduleRepository _targetRangeScheduleRepo;
    private readonly ITempBasalRateReresolver _tempBasalRates;
    private readonly ILoopClosedLoopStamper _closedLoop;
    private readonly IProfileMoveStamper _moves;
    private readonly IProfileProjectionService _projection;
    private readonly IAuditContext _auditContext;
    private readonly IRemoteControlRegistrationRepository _registrations;
    private readonly TimeProvider _time;

    /// <param name="therapySettingsRepo">Repository for <see cref="V4Models.TherapySettings"/> records.</param>
    /// <param name="basalScheduleRepo">Repository for <see cref="V4Models.BasalSchedule"/> records.</param>
    /// <param name="carbRatioScheduleRepo">Repository for <see cref="V4Models.CarbRatioSchedule"/> records.</param>
    /// <param name="sensitivityScheduleRepo">Repository for <see cref="V4Models.SensitivitySchedule"/> records.</param>
    /// <param name="targetRangeScheduleRepo">Repository for <see cref="V4Models.TargetRangeSchedule"/> records.</param>
    /// <param name="tempBasalRates">Re-resolves the percent temp basals a written basal schedule covers.</param>
    /// <param name="closedLoop">Restamps the Loop snapshots written Loop settings govern.</param>
    /// <param name="moves">Restamps the documents that depended on a document a write moved, at its old time.</param>
    /// <param name="projection">Resolves the document an id sent with <c>isValid: false</c> names.</param>
    /// <param name="auditContext">Mutation audit context used for reconciliation deletes.</param>
    /// <param name="logger">Logger instance for this decomposer.</param>
    /// <param name="registrations">The registration reads serve, which a document sent back as read echoes.</param>
    /// <param name="time">When remote-control fields are written (<see cref="ProfileUploaderFields.RemoteControlWrittenAtKey"/>).</param>
    public ProfileDecomposer(
        ITherapySettingsRepository therapySettingsRepo,
        IBasalScheduleRepository basalScheduleRepo,
        ICarbRatioScheduleRepository carbRatioScheduleRepo,
        ISensitivityScheduleRepository sensitivityScheduleRepo,
        ITargetRangeScheduleRepository targetRangeScheduleRepo,
        ITempBasalRateReresolver tempBasalRates,
        ILoopClosedLoopStamper closedLoop,
        IProfileMoveStamper moves,
        IProfileProjectionService projection,
        IAuditContext auditContext,
        ILogger<ProfileDecomposer> logger,
        IRemoteControlRegistrationRepository registrations,
        TimeProvider time)
        : base(logger)
    {
        _therapySettingsRepo = therapySettingsRepo;
        _basalScheduleRepo = basalScheduleRepo;
        _carbRatioScheduleRepo = carbRatioScheduleRepo;
        _sensitivityScheduleRepo = sensitivityScheduleRepo;
        _targetRangeScheduleRepo = targetRangeScheduleRepo;
        _tempBasalRates = tempBasalRates;
        _closedLoop = closedLoop;
        _moves = moves;
        _projection = projection;
        _auditContext = auditContext;
        _registrations = registrations;
        _time = time;
    }

    /// <inheritdoc />
    public async Task<V4Models.InvalidatingDecomposition<Profile>> DecomposeBatchAsync(
        IReadOnlyList<Profile> profiles, WriteOrigin origin, CancellationToken ct = default)
    {
        var stamp = StampOf(origin);
        var result = new V4Models.InvalidatingDecomposition<Profile>();
        if (!profiles.Any(p => p.IsValid == false))
        {
            await DecomposeBatchAsync(profiles, origin, stamp, result, into: null, await ReadStoredAsync(profiles, ct), ct);
            return result;
        }

        var (writing, stored) = await SettleInvalidAsync(profiles, origin, result, ct);
        if (writing.Count > 0)
            await DecomposeBatchAsync(writing, origin, stamp, result, into: null, stored, ct);
        return result;
    }

    /// <summary>
    /// The stored rows of every document <paramref name="profiles"/> name, in one read: the one a write
    /// takes, which each phase of it then shares.
    /// </summary>
    private async Task<StoredRows> ReadStoredAsync(IReadOnlyList<Profile> profiles, CancellationToken ct)
    {
        var ids = profiles
            .Where(profile => profile.Id is not null)
            .Select(profile => profile.Id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return await _therapySettingsRepo.GetDocumentRowsAsync(ids, ct);
    }

    /// <summary>
    /// How a write of <paramref name="origin"/> stamps the remote-control fields when its caller does not say: an
    /// import is history, not stamped, and any other write is the uploader's own, stamped when received.
    /// </summary>
    private static RemoteControlStamp StampOf(WriteOrigin origin) =>
        origin == WriteOrigin.Backfill ? RemoteControlStamp.None : RemoteControlStamp.Received;

    /// <summary>
    /// Settles the documents of <paramref name="profiles"/> sent with <c>isValid: false</c> by
    /// <see cref="InvalidUploads{TUpload}"/>: one whose id holds live stores deletes them, and one whose
    /// id holds none is stored deleted. A document is named only by its id, resolved first as PUT and
    /// DELETE resolve it, and a deleted one is found by the stores it carries.
    /// </summary>
    /// <returns>
    /// The documents that write as usual, and the stored rows of the batch's documents read once for the whole
    /// write. The rows of a document this deletes stay in them, stale, and no writing document uses them: the
    /// versions of an id share the validity of the last, so the id of a deleted document is in no writing one.
    /// </returns>
    private async Task<(List<Profile> Writing, StoredRows Stored)> SettleInvalidAsync(
        IReadOnlyList<Profile> profiles, WriteOrigin origin, V4Models.InvalidatingDecomposition<Profile> result, CancellationToken ct)
    {
        var invalid = profiles
            .Where(p => p.Id is not null)
            .GroupBy(p => p.Id!, StringComparer.Ordinal)
            .Where(v => v.Last().IsValid == false)
            .ToList();
        var documentIds = await _projection.ResolveDocumentIdsAsync([.. invalid.Select(v => v.Key)], ct);
        foreach (var versions in invalid)
        {
            if (documentIds.TryGetValue(versions.Key, out var documentId))
            {
                foreach (var version in versions)
                    version.Id = documentId;
            }
        }

        var stored = await ReadStoredAsync(profiles, ct);
        var indexed = profiles.Select((profile, index) => (Profile: profile, Index: index)).ToList();

        var sorted = await InvalidUploads<(Profile Profile, int Index)>.SortAsync(indexed, indexed, new(
            p => p.Profile.Id,
            p => p.Index,
            p => p.Profile.IsValid,
            (p, valid) => p.Profile.IsValid = valid,
            p => stored.ContainsKey(p.Profile.Id!),
            _ => true,
            async (unstored, token) =>
            {
                var stores = profiles
                    .Where(p => p.Id is not null && unstored.Contains(p.Id))
                    .SelectMany(p => p.Store.Keys.Select(store => (LegacyId: LegacyIdCase.DocumentKey(p.Id!, store), DocumentId: p.Id!)))
                    .DistinctBy(s => s.LegacyId, StringComparer.Ordinal)
                    .ToDictionary(s => s.LegacyId, s => s.DocumentId, StringComparer.Ordinal);
                var deleted = await _therapySettingsRepo.GetDeletedLegacyIdsAsync(stores.Keys, token);
                return deleted.Select(legacyId => stores[legacyId]).ToHashSet(StringComparer.Ordinal);
            }), ct);

        using (SystemAttributedBatchWrites(_auditContext))
        {
            foreach (var (profile, _) in sorted.Invalidating.DistinctBy(p => p.Profile.Id, StringComparer.Ordinal))
            {
                if (await DeleteDocumentAsync(profile.Id!, origin, ct) > 0)
                    result.AddInvalidated(profile);
            }
        }

        if (sorted.StoredDeleted.Count > 0)
            await StoreDeletedAsync([.. sorted.StoredDeleted.Select(p => p.Profile)], ct);

        return ([.. sorted.Writing.Select(p => p.Profile)], stored);
    }

    /// <summary>
    /// The versions a decomposition created, moved or removed, which the schedule-derived temp basal
    /// rates (<see cref="ITempBasalRateReresolver"/>) and the Loop snapshots their settings govern
    /// (<see cref="ILoopClosedLoopStamper"/>) follow once it has committed.
    /// </summary>
    private sealed class ScheduleChanges
    {
        public List<(string ProfileName, DateTime Start)> Versions { get; } = [];

        /// <summary>The starts of settings versions, any of which may carry or drop <c>dosingEnabled</c>.</summary>
        public List<DateTime> LoopSettings { get; } = [];
    }

    /// <summary>
    /// Runs <paramref name="write"/>, then follows <paramref name="changes"/> and ends <paramref name="moves"/>, also
    /// after a write that stopped between two tables: sent again, it finds the tables it wrote unchanged and would
    /// follow nothing for them.
    /// </summary>
    private async Task FollowingAsync(
        IReadOnlyList<(string DocumentId, ProfileMove Move)> moves, ScheduleChanges changes, Func<Task> write)
    {
        try
        {
            await write();
        }
        finally
        {
            try
            {
                await FollowAsync(changes);
            }
            finally
            {
                await EndMovesAsync(moves);
            }
        }
    }

    private async Task FollowAsync(ScheduleChanges changes)
    {
        await _tempBasalRates.AfterSchedulesWrittenAsync(changes.Versions);
        await _closedLoop.AfterLoopSettingsWrittenAsync(changes.LoopSettings);
    }

    /// <summary>
    /// Four phases with a fixed set of queries whatever the batch's size, except that each stored
    /// document the write moves costs a store-index read and a stamp (<see cref="IProfileMoveStamper"/>).
    /// The phases: the stored default and newest document are read; every store of every document
    /// is mapped; the therapy settings anchors and then each schedule table are written in one bulk
    /// upsert each; and the changed versions are followed (<see cref="ScheduleChanges"/>), unless
    /// the caller passed <paramref name="into"/> to follow them itself with what else it changed.
    /// </summary>
    /// <remarks>
    /// Store removal during document replacement is system-attributed; ordinary writes retain the caller's attribution.
    /// <para>
    /// The therapy settings row anchors each group's correlation id, and the four schedules are
    /// stamped with whatever it resolves to. Reading it back rather than reusing the minted id is
    /// what keeps an unchanged re-upsert free of writes, and stamping the schedules from it is
    /// what keeps the group whole: the five tables are written in five separate saves, so a
    /// sibling lost to a cancelled sync is recreated on the next one, and it has to rejoin the
    /// group rather than fork it. ProfileProjectionService loads the schedules by this id. A refused
    /// anchor leaves its schedules nothing to converge on, so they are not written: under the minted
    /// id they would fork off the settings row they belong to rather than join it.
    /// </para>
    /// </remarks>
    private async Task DecomposeBatchAsync(
        IReadOnlyList<Profile> profiles, WriteOrigin origin, RemoteControlStamp stamp, V4Models.InvalidatingDecomposition<Profile> result,
        ScheduleChanges? into, StoredRows stored, CancellationToken ct)
    {
        if (into is not null)
        {
            await WriteStoresAsync(profiles, origin, stamp, result, into, stored, ct);
            return;
        }

        var changes = new ScheduleChanges();
        await FollowingAsync(
            await BeginMovesAsync(profiles, stored, ct), changes,
            () => WriteStoresAsync(profiles, origin, stamp, result, changes, stored, ct));
    }

    /// <summary>
    /// For each document of <paramref name="profiles"/> already stored, the rows that depend on it at the
    /// time its newest row holds (<see cref="IProfileMoveStamper"/>), read before a write that may move it.
    /// </summary>
    /// <param name="profiles">The documents about to be written.</param>
    /// <param name="stored">The documents' stored rows, read before the write.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<IReadOnlyList<(string DocumentId, ProfileMove Move)>> BeginMovesAsync(
        IReadOnlyList<Profile> profiles,
        StoredRows stored,
        CancellationToken ct)
    {
        var documents = profiles
            .Where(profile => profile.Id is not null && CarriesWritableStore(profile))
            .GroupBy(profile => profile.Id!, StringComparer.Ordinal)
            .ToList();
        if (documents.Count == 0)
            return [];

        var moves = new List<(string DocumentId, ProfileMove Move)>();
        foreach (var document in documents)
        {
            if (!stored.TryGetValue(document.Key, out var rows) || rows.MaxBy(row => row.Timestamp) is not { } newest)
                continue;

            var to = document.Select(VersionStart).FirstOrDefault(start => start != newest.Timestamp, newest.Timestamp);
            moves.Add((document.Key, await _moves.BeforeWriteAsync(newest, to, ct)));
        }

        return moves;
    }

    /// <summary>
    /// Raises the stamp of what depended on each document <paramref name="moves"/> read.
    /// A failed read-back is logged, as the stamper logs its own failures, and never hides the write's outcome.
    /// </summary>
    private async Task EndMovesAsync(IReadOnlyList<(string DocumentId, ProfileMove Move)> moves)
    {
        var read = moves.Where(m => m.Move.Dependents.Count > 0).ToList();
        if (read.Count == 0)
            return;

        try
        {
            var written = await _therapySettingsRepo.GetDocumentRowsAsync(
                [.. read.Select(m => m.DocumentId)], CancellationToken.None);
            foreach (var (documentId, move) in read)
            {
                if (written.TryGetValue(documentId, out var rows) && rows.MaxBy(row => row.Timestamp) is { } newest)
                    await _moves.AfterWriteAsync(move, newest);
            }
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogWarning(ex, "Could not read back the profile documents a write moved to stamp what depended on them");
        }
    }

    /// <summary>
    /// Whether <paramref name="storeName"/> has the <c>{name}@@@@@{mills}</c> shape of a Profile
    /// Switch's inline profile. Nightscout only ever builds such a store in memory
    /// (lib/profilefunctions.js); one arriving stored is a pre-activation instance's switch snapshot,
    /// which is the switch's <see cref="V4Models.ProfileActivation"/> snapshot here and no profile.
    /// </summary>
    internal static bool IsProfileSwitchStoreName(string storeName) => ProfileSwitchStoreName.IsMatch(storeName);

    /// <summary>
    /// Whether <paramref name="profile"/> carries a store a decomposition writes, which is any but a
    /// profile-switch snapshot (<see cref="IsProfileSwitchStoreName"/>). The one rule for "nothing to write".
    /// </summary>
    internal static bool CarriesWritableStore(Profile profile) =>
        profile.Store.Keys.Any(store => !IsProfileSwitchStoreName(store));

    private static readonly Regex ProfileSwitchStoreName = new($"{V4Models.ProfileDisplayName.SwitchMarker}[0-9]+$", RegexOptions.Compiled);

    /// <summary>
    /// The ids of the documents of <paramref name="profiles"/> that no live row in <paramref name="stored"/> holds and
    /// whose user deleted or erased some of it. Nothing is read when every document is stored.
    /// </summary>
    private async Task<IReadOnlySet<string>> UserDeletedDocumentsAsync(
        IEnumerable<Profile> profiles, StoredRows stored, CancellationToken ct)
    {
        var absent = profiles
            .Select(profile => profile.Id)
            .OfType<string>()
            .Where(id => !stored.ContainsKey(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return absent.Count == 0
            ? new HashSet<string>()
            : await _therapySettingsRepo.GetUserDeletedDocumentIdsAsync(absent, ct);
    }

    /// <summary>The write phases of <see cref="DecomposeBatchAsync(IReadOnlyList{Profile}, WriteOrigin, RemoteControlStamp, V4Models.InvalidatingDecomposition{Profile}, ScheduleChanges?, StoredRows, CancellationToken)"/>.</summary>
    private async Task WriteStoresAsync(
        IReadOnlyList<Profile> profiles,
        WriteOrigin origin,
        RemoteControlStamp stamp,
        V4Models.InvalidatingDecomposition<Profile> result,
        ScheduleChanges changes,
        StoredRows stored,
        CancellationToken ct)
    {
        var firstMinted = Guid.CreateVersion7();
        result.CorrelationId = firstMinted;

        var entries = StoreEntries(profiles, firstMinted);
        var deletedDocuments = await UserDeletedDocumentsAsync(profiles, stored, ct);
        var refusedDocuments = profiles
            .Where(profile => profile.Id is { } id && deletedDocuments.Contains(id))
            .ToHashSet<Profile>(ReferenceEqualityComparer.Instance);
        // NIGHTSCOUT-COMPAT: Nightscout 15.0.9 inserts a re-sent document its user deleted. Here a document with no
        // live row, of which a user deleted or erased any row, is refused whole, whatever stores it sends or none, so it is neither
        // announced nor allowed to claim the default. Of a document that has a live row only a store whose key a user deleted is refused.
        // A key a live row holds is never refused (RecreationBlocks.From), so only the ids no stored live row holds are asked.
        var live = stored.Values.SelectMany(rows => rows).Select(row => row.LegacyId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var unheld = entries.Select(e => e.LegacyId).Where(id => !live.Contains(id)).Distinct(StringComparer.Ordinal).ToList();
        IReadOnlySet<string> refused = unheld.Count == 0
            ? new HashSet<string>()
            : (await _therapySettingsRepo.GetHeldLegacyIdsAsync(unheld, ct)).DeletedByUser;
        refusedDocuments.UnionWith(entries
            .GroupBy<StoreEntry, Profile>(e => e.Profile, ReferenceEqualityComparer.Instance)
            .Where(d => d.All(e => refused.Contains(e.LegacyId)))
            .Select(d => d.Key));
        foreach (var document in refusedDocuments)
            result.AddRefused(document);
        result.SkippedDeleted += entries.Count(e => refusedDocuments.Contains(e.Profile));
        entries = [.. entries.Where(e => !refusedDocuments.Contains(e.Profile))];

        if (entries.Count == 0)
            return;

        var claim = await ResolveDefaultClaimAsync(entries, refused, ct);
        var storedDefaults = claim.Claims
            ? []
            : (await _therapySettingsRepo.GetDefaultsAsync(ct))
                .Select(d => d.LegacyId).OfType<string>().ToHashSet(StringComparer.Ordinal);

        var registration = await _registrations.GetNewestAsync(ct);
        var savedBack = await SavedBackAsync(profiles, stored, ct);
        var now = _time.GetUtcNow().UtcDateTime;
        var anchors = await _therapySettingsRepo.BulkUpsertByLegacyIdAsync(
            entries.Select(e => MapToTherapySettings(
                e.Profile, e.Data, e.StoreName, e.LegacyId,
                claim.Claims ? e.LegacyId == claim.LegacyId : storedDefaults.Contains(e.LegacyId),
                e.MintedCorrelationId, WrittenAt(e.Profile, stamp, now), registration,
                e.Profile.Id is { } id && savedBack.Replacing.Contains(id) ? savedBack.Echoes : null)).ToList(),
            origin, preserveStoredCorrelationId: true, ct);
        Record(result, anchors);
        var changedSettings = Changed(anchors).ToList();
        changes.Versions.AddRange(changedSettings.Select(VersionKey));
        changes.LoopSettings.AddRange(changedSettings.Select(s => s.Timestamp));

        if (claim.Claims)
        {
            var claimedId = claim.LegacyId is not null && anchors.Outcomes.TryGetValue(claim.LegacyId, out var claimed)
                ? claimed.Record.Id
                : (Guid?)null;
            await _therapySettingsRepo.SetDefaultAsync(claimedId, ct);
        }

        var groups = entries
            .Where(e => anchors.Outcomes.ContainsKey(e.LegacyId))
            .Select(e => (Entry: e, CorrelationId: anchors.Outcomes[e.LegacyId].Record.CorrelationId ?? e.MintedCorrelationId))
            .ToList();
        if (groups.Count < entries.Count)
        {
            Logger.LogDebug(
                "Skipped schedules for {Count} profile store(s) whose therapy settings were not written: identity held by a deleted row, or the legacy id repeated in the batch",
                entries.Count - groups.Count);
        }

        if (groups.Count == 0)
            return;

        var basal = await _basalScheduleRepo.BulkUpsertByLegacyIdAsync(
            groups.Select(g => MapToBasalSchedule(g.Entry.Profile, g.Entry.Data, g.Entry.StoreName, g.Entry.LegacyId, g.CorrelationId)).ToList(),
            origin, ct: ct);
        Record(result, basal);
        changes.Versions.AddRange(Changed(basal).Select(VersionKey));
        Record(result, await _carbRatioScheduleRepo.BulkUpsertByLegacyIdAsync(
            groups.Select(g => MapToCarbRatioSchedule(g.Entry.Profile, g.Entry.Data, g.Entry.StoreName, g.Entry.LegacyId, g.CorrelationId)).ToList(),
            origin, ct: ct));
        Record(result, await _sensitivityScheduleRepo.BulkUpsertByLegacyIdAsync(
            groups.Select(g => MapToSensitivitySchedule(g.Entry.Profile, g.Entry.Data, g.Entry.StoreName, g.Entry.LegacyId, g.CorrelationId)).ToList(),
            origin, ct: ct));
        Record(result, await _targetRangeScheduleRepo.BulkUpsertByLegacyIdAsync(
            groups.Select(g => MapToTargetRangeSchedule(g.Entry.Profile, g.Entry.Data, g.Entry.StoreName, g.Entry.LegacyId, g.CorrelationId, Logger)).ToList(),
            origin, ct: ct));
    }

    /// <summary>
    /// What past registrations served (<see cref="ProfileUploaderFields.Keep"/>), and which of <paramref name="profiles"/>
    /// carrying remote-control fields replace a document already stored: a read saved back can only be such a write
    /// (a PUT, a socket <c>dbUpdate</c>, or a POST or <c>dbAdd</c> of a stored <c>_id</c> or the id a stored document was served under), and an upload of a new
    /// document is never one.
    /// </summary>
    private async Task<(IReadOnlyList<V4Models.RemoteControlEcho> Echoes, IReadOnlySet<string> Replacing)> SavedBackAsync(
        IReadOnlyList<Profile> profiles, StoredRows stored, CancellationToken ct)
    {
        var ids = profiles.Where(ProfileUploaderFields.CarriesRemoteControl)
            .Select(p => p.Id).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0 || await _registrations.GetServedEchoesAsync(ct) is not { Count: > 0 } echoes)
            return ([], new HashSet<string>());

        return (echoes, ids.Where(stored.ContainsKey).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// The stores of <paramref name="profiles"/>, leaving out profile-switch snapshots. <paramref name="firstMinted"/> is the
    /// correlation id minted for the first profile with a store.
    /// </summary>
    private List<StoreEntry> StoreEntries(IReadOnlyList<Profile> profiles, Guid firstMinted)
    {
        var entries = new List<StoreEntry>();
        var first = true;
        foreach (var profile in profiles)
        {
            if (profile.Store.Count == 0)
            {
                Logger.LogWarning("Profile {Id} has no store entries, skipping decomposition", profile.Id);
                continue;
            }

            // One id per profile, as the single-profile path always minted, so a profile's stores
            // created together share it and two profiles created together do not.
            var minted = first ? firstMinted : Guid.CreateVersion7();
            first = false;
            foreach (var (storeName, profileData) in profile.Store)
            {
                if (IsProfileSwitchStoreName(storeName))
                {
                    Logger.LogDebug("Skipped profile switch store {StoreName} of profile {Id}", storeName, profile.Id);
                    continue;
                }

                entries.Add(new StoreEntry(profile, storeName, profileData, LegacyIdCase.DocumentKey(profile.Id!, storeName), minted));
            }
        }

        return entries;
    }

    /// <summary>
    /// Stores every named profile of <paramref name="profiles"/> as V4 records already deleted, so only
    /// v3 history serves each document, with <c>isValid: false</c>.
    /// </summary>
    /// <remarks>
    /// The delete is the system's (<see cref="InvalidUploads{TUpload}"/>). A document stored deleted is
    /// in force nowhere, so it claims no default and no schedule-derived rate or Loop snapshot follows it.
    /// </remarks>
    private async Task StoreDeletedAsync(IReadOnlyList<Profile> profiles, CancellationToken ct)
    {
        var entries = StoreEntries(profiles, Guid.CreateVersion7());
        if (entries.Count == 0)
            return;

        using var _ = SystemAttributedBatchWrites(_auditContext);
        await _therapySettingsRepo.StoreDeletedAsync(
            [.. entries.Select(e => MapToTherapySettings(e.Profile, e.Data, e.StoreName, e.LegacyId, isDefault: false, e.MintedCorrelationId))], ct);
        await _basalScheduleRepo.StoreDeletedAsync(
            [.. entries.Select(e => MapToBasalSchedule(e.Profile, e.Data, e.StoreName, e.LegacyId, e.MintedCorrelationId))], ct);
        await _carbRatioScheduleRepo.StoreDeletedAsync(
            [.. entries.Select(e => MapToCarbRatioSchedule(e.Profile, e.Data, e.StoreName, e.LegacyId, e.MintedCorrelationId))], ct);
        await _sensitivityScheduleRepo.StoreDeletedAsync(
            [.. entries.Select(e => MapToSensitivitySchedule(e.Profile, e.Data, e.StoreName, e.LegacyId, e.MintedCorrelationId))], ct);
        await _targetRangeScheduleRepo.StoreDeletedAsync(
            [.. entries.Select(e => MapToTargetRangeSchedule(e.Profile, e.Data, e.StoreName, e.LegacyId, e.MintedCorrelationId, Logger))], ct);
    }

    /// <summary>
    /// Whether this batch settles the tenant's default profile (see <see cref="V4Models.TherapySettings.IsDefault"/>),
    /// and which store it settles on.
    /// </summary>
    /// <remarks>
    /// Nightscout reads the default from the newest profile document (<c>startDate</c> desc, then
    /// <c>_id</c> desc) as <c>store[defaultProfile]</c>, an exact key lookup. So only the batch's
    /// newest document claims, and only when nothing already stored is newer; a document whose
    /// <c>defaultProfile</c> names none of its stores claims with no store, leaving no default, as
    /// Nightscout finds none. A batch that does not claim keeps the stored flags as they are, so
    /// re-syncing an older document neither takes the default nor drops a user's choice.
    /// <para>
    /// A document whose default store is one it carries but is not written (<paramref name="refused"/>, a store a user
    /// deleted, or a profile switch's inline store, which is no profile here) cannot take the default, so it is left out
    /// when the newest document is chosen: the one before it claims, as when they are sent one at a time, and when none
    /// can, the stored default stays. A row a live row holds is updated, one a system deleted is written again, and a
    /// store repeated in the batch is written once, so none of these is left out.
    /// </para>
    /// A document sent more than once in the batch claims as its last version, the one the bulk upsert
    /// writes. A batch with no entries to claim through, as when every document was refused, claims nothing.
    /// </remarks>
    private async Task<DefaultClaim> ResolveDefaultClaimAsync(
        List<StoreEntry> entries, IReadOnlySet<string> refused, CancellationToken ct)
    {
        var newest = entries
            .Select(e => e.Profile)
            .GroupBy(p => p.Id, StringComparer.Ordinal)
            .Select(versions => versions.Last())
            .Where(p => DefaultStoreOf(p) is not { } store || !IsUnwritten(p, store, refused))
            .OrderByDescending(VersionStart)
            .ThenByDescending(p => p.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        if (newest is null)
            return new DefaultClaim(false, null);

        var storedNewest = await _therapySettingsRepo.GetNewestDocumentRowAsync(ct);
        var claims = storedNewest is null
            || storedNewest.Timestamp <= VersionStart(newest)
            || storedNewest.LegacyId?.StartsWith(LegacyIdCase.DocumentKey(newest.Id!, string.Empty), StringComparison.Ordinal) == true;
        if (!claims)
            return new DefaultClaim(false, null);

        return new DefaultClaim(true, DefaultStoreOf(newest) is { } store ? LegacyIdCase.DocumentKey(newest.Id!, store) : null);
    }

    /// <summary>The store <paramref name="profile"/> names as its default among those it carries, an exact match.</summary>
    private static string? DefaultStoreOf(Profile profile) =>
        profile.Store.Keys.FirstOrDefault(k => string.Equals(k, profile.DefaultProfile, StringComparison.Ordinal));

    private static bool IsUnwritten(Profile profile, string store, IReadOnlySet<string> refused) =>
        IsProfileSwitchStoreName(store) || refused.Contains(LegacyIdCase.DocumentKey(profile.Id!, store));

    /// <summary>The outcome of <see cref="ResolveDefaultClaimAsync"/>.</summary>
    private sealed record DefaultClaim(bool Claims, string? LegacyId);

    /// <summary>One named profile inside one legacy profile document, with the id minted for that document.</summary>
    private sealed record StoreEntry(
        Profile Profile, string StoreName, ProfileData Data, string LegacyId, Guid MintedCorrelationId);

    /// <summary>The upserted versions a write created or changed, rather than left as they were.</summary>
    private static IEnumerable<TRecord> Changed<TRecord>(LegacyUpsertBatch<TRecord> batch)
        where TRecord : class, V4Models.IV4Record =>
        batch.Outcomes.Values
            .Where(o => o.Outcome != UpsertOutcome.Unchanged)
            .Select(o => o.Record);

    private static (string ProfileName, DateTime Start) VersionKey<TRecord>(TRecord version)
        where TRecord : V4Models.IV4Record, V4Models.IProfileScoped =>
        (version.ProfileName, version.Timestamp);

    private static void Record<TRecord>(
        V4Models.DecompositionResult result, LegacyUpsertBatch<TRecord> batch)
        where TRecord : class, V4Models.IV4Record
    {
        result.SkippedDeleted += batch.SkippedDeleted;
        foreach (var outcome in batch.Outcomes.Values)
        {
            var records = outcome.Outcome switch
            {
                UpsertOutcome.Created => result.CreatedRecords,
                UpsertOutcome.Updated => result.UpdatedRecords,
                _ => result.UnchangedRecords,
            };
            records.Add(outcome.Record);
        }
    }

    /// <summary>
    /// Whether <paramref name="sent"/> would store what <paramref name="newest"/>, the newest stored document, holds, and
    /// start no earlier: both state the same but for their dates.
    /// </summary>
    internal static bool Restates(Profile sent, Profile newest)
    {
        if (VersionStart(sent) < VersionStart(newest) || sent.DefaultProfile != newest.DefaultProfile)
            return false;

        var stores = WritableStores(sent);
        return stores.Count > 0 && stores.SetEquals(WritableStores(newest))
            && stores.All(store => JsonElement.DeepEquals(Stated(sent, store), Stated(newest, store)));

        static HashSet<string> WritableStores(Profile profile) =>
            profile.Store.Keys.Where(store => !IsProfileSwitchStoreName(store)).ToHashSet(StringComparer.Ordinal);

        static JsonElement Stated(Profile profile, string store)
        {
            var data = profile.Store[store];
            var settings = MapToTherapySettings(profile, data, store, string.Empty, isDefault: false, correlationId: null);
            settings.StartDate = null;
            settings.AdditionalProperties = ProfileUploaderFields.WithoutDates(settings.AdditionalProperties);
            V4Models.V4RecordBase[] rows =
            [
                settings,
                MapToBasalSchedule(profile, data, store, string.Empty, null),
                MapToCarbRatioSchedule(profile, data, store, string.Empty, null),
                MapToSensitivitySchedule(profile, data, store, string.Empty, null),
                MapToTargetRangeSchedule(profile, data, store, string.Empty, null),
            ];
            foreach (var row in rows)
                (row.Id, row.Timestamp) = (Guid.Empty, default);
            return JsonSerializer.SerializeToElement(rows.Cast<object>());
        }
    }

    #region Mapping Methods

    /// <summary>
    /// The instant every version decomposed from <paramref name="profile"/> starts: its <c>startDate</c>,
    /// else its <c>mills</c>, else its <c>created_at</c>, else the epoch.
    /// </summary>
    /// <remarks>
    /// <c>startDate</c> leads as in Nightscout, which sets a document's <c>mills</c> from it on load
    /// (profilefunctions.js), so an editor that changes it and echoes the <c>mills</c> it read moves
    /// the document.
    /// </remarks>
    internal static DateTime VersionStart(Profile profile)
    {
        if (UploaderTimestamp.ParseUtcDateTime(profile.StartDate) is { } start)
            return start;

        // NIGHTSCOUT-COMPAT: Nightscout gives a document with no readable startDate no time (NaN), so it
        // is never in force at a time and is read only when it heads the list. Its mills or created_at
        // place it where its client meant it instead. A zone-less startDate is read as UTC where
        // Nightscout reads it in the server's zone, which is UTC in its container image.
        // One that deletes by its id needs no time a date can hold.
        if (profile.Mills != 0 && (profile.IsValid != false || RepresentableInstant.Holds(profile.Mills)))
            return profile.Mills.ToUtcDateTime();

        return UploaderTimestamp.ParseUtcDateTime(profile.CreatedAt) ?? DateTime.UnixEpoch;
    }

    /// <summary>
    /// When <paramref name="profile"/>'s remote-control fields count as written (<see cref="RemoteControlStamp"/>), or
    /// null for none. A document's own time is the later of its <c>srvModified</c> (or, without one, its <c>mills</c> or
    /// <c>startDate</c>) and its <c>created_at</c>, which an uploader sets when it uploads, and never later than now.
    /// </summary>
    internal static DateTime? WrittenAt(Profile profile, RemoteControlStamp stamp, DateTime now) =>
        stamp switch
        {
            RemoteControlStamp.Received => now,
            RemoteControlStamp.DocumentTime => new[]
                {
                    profile.SrvModified?.ToUtcDateTime(), UploaderTimestamp.ParseUtcDateTime(profile.CreatedAt),
                }.Max() is { } written
                ? (written < now ? written : now)
                : null,
            RemoteControlStamp.None => null,
            _ => throw new ArgumentOutOfRangeException(nameof(stamp), stamp, null),
        };

    internal static V4Models.TherapySettings MapToTherapySettings(
        Profile profile,
        ProfileData profileData,
        string storeName,
        string legacyId,
        bool isDefault,
        Guid? correlationId,
        DateTime? writtenAt = null,
        V4Models.RemoteControlRegistration? registration = null,
        IReadOnlyCollection<V4Models.RemoteControlEcho>? servedBefore = null)
    {
        return Anchored(profile, legacyId, correlationId, new V4Models.TherapySettings
        {
            ProfileName = storeName,
            Timezone = profileData.Timezone,
            Units = profileData.Units ?? profile.Units,
            Dia = profileData.Dia ?? 0,
            CarbsHr = profileData.CarbsHr,
            Delay = profileData.Delay ?? 0,
            PerGIValues = profileData.PerGIValues,
            CarbsHrHigh = profileData.CarbsHrHigh,
            CarbsHrMedium = profileData.CarbsHrMedium,
            CarbsHrLow = profileData.CarbsHrLow,
            DelayHigh = profileData.DelayHigh,
            DelayMedium = profileData.DelayMedium,
            DelayLow = profileData.DelayLow,
            LoopSettings = profile.LoopSettings,
            IsAPNSProduction = ProfileUploaderFields.StoredApnsProduction(profile, registration, servedBefore),
            App = profile.App,
            UtcOffset = profile.UtcOffset,
            AdditionalProperties = ProfileUploaderFields.Keep(null, profile, writtenAt, registration, servedBefore),
            IsDefault = isDefault,
            DocumentDefaultProfile = profile.DefaultProfile,
            EnteredBy = profile.EnteredBy,
            IsExternallyManaged = profile.IsExternallyManaged,
            StartDate = RecordTime.FitUploaded(profile.StartDate, ColumnLengths.TherapySettings.StartDate),
        });
    }

    internal static V4Models.BasalSchedule MapToBasalSchedule(
        Profile profile,
        ProfileData profileData,
        string storeName,
        string legacyId,
        Guid? correlationId)
    {
        return Anchored(profile, legacyId, correlationId, new V4Models.BasalSchedule
        {
            ProfileName = storeName,
            Entries = ConvertTimeValues(profileData.Basal),
        });
    }

    internal static V4Models.CarbRatioSchedule MapToCarbRatioSchedule(
        Profile profile,
        ProfileData profileData,
        string storeName,
        string legacyId,
        Guid? correlationId)
    {
        return Anchored(profile, legacyId, correlationId, new V4Models.CarbRatioSchedule
        {
            ProfileName = storeName,
            Entries = ConvertTimeValues(profileData.CarbRatio),
        });
    }

    internal static V4Models.SensitivitySchedule MapToSensitivitySchedule(
        Profile profile,
        ProfileData profileData,
        string storeName,
        string legacyId,
        Guid? correlationId)
    {
        return Anchored(profile, legacyId, correlationId, new V4Models.SensitivitySchedule
        {
            ProfileName = storeName,
            Entries = ConvertSensitivityValues(profileData.Sens, profileData.Units ?? profile.Units),
        });
    }

    internal static V4Models.TargetRangeSchedule MapToTargetRangeSchedule(
        Profile profile,
        ProfileData profileData,
        string storeName,
        string legacyId,
        Guid? correlationId,
        ILogger? logger = null)
    {
        var entries = MergeTargets(
            profileData.TargetLow, profileData.TargetHigh, profileData.Units ?? profile.Units, out var undone);
        if (undone)
        {
            logger?.LogWarning(
                "Profile store {StoreName} ({LegacyId}) is labelled mmol but its targets are mg/dL: stored them as mg/dL. Its ISF is stored as uploaded and may be 18 times too large",
                storeName,
                legacyId);
        }

        return Anchored(profile, legacyId, correlationId, new V4Models.TargetRangeSchedule
        {
            ProfileName = storeName,
            Entries = entries,
        });
    }

    /// <summary>
    /// The fields the five records of a store share; <c>DataSource</c> is the connector that published the
    /// profile (<see cref="Profile.DataSource"/>), and <c>Device</c> stays the uploader's own name.
    /// </summary>
    private static TRecord Anchored<TRecord>(Profile profile, string legacyId, Guid? correlationId, TRecord record)
        where TRecord : V4Models.V4RecordBase
    {
        record.LegacyId = legacyId;
        record.Timestamp = VersionStart(profile);
        record.Device = profile.EnteredBy;
        record.DataSource = profile.DataSource;
        record.CorrelationId = correlationId;
        return record;
    }

    #endregion

    #region Conversion Helpers

    /// <summary>
    /// Converts a list of legacy <see cref="TimeValue"/> entries into v4 <see cref="V4Models.ScheduleEntry"/> records,
    /// normalising each value's time representation via <see cref="TimeValue.EnsureTimeAsSeconds"/>.
    /// </summary>
    /// <param name="timeValues">The legacy time-value list (e.g. basal, carb-ratio, or sensitivity entries).</param>
    /// <returns>A list of <see cref="V4Models.ScheduleEntry"/> with <c>Time</c>, <c>Value</c>, and <c>TimeAsSeconds</c> populated.</returns>
    internal static List<V4Models.ScheduleEntry> ConvertTimeValues(List<TimeValue> timeValues)
    {
        return timeValues.Select(tv =>
        {
            tv.EnsureTimeAsSeconds();
            return new V4Models.ScheduleEntry
            {
                Time = tv.Time,
                Value = tv.Value,
                TimeAsSeconds = tv.TimeAsSeconds,
            };
        }).ToList();
    }

    /// <summary>
    /// Converts insulin sensitivity (ISF) time-values into v4 <see cref="V4Models.ScheduleEntry"/>
    /// records, normalising mmol profiles to mg/dL per unit.
    /// </summary>
    /// <remarks>
    /// Unlike basal (U/hr) and carb-ratio (g/U), ISF is glucose-unit-dependent: a mmol profile
    /// stores it as mmol/L per unit. <see cref="Services.Profiles.Resolvers.SensitivityResolver"/>
    /// and its consumers treat the schedule as mg/dL per unit (its default is 50), so mmol values
    /// are converted here at write time rather than each reader guessing.
    /// </remarks>
    /// <param name="timeValues">The sensitivity time-value entries from the profile store.</param>
    /// <param name="units">The profile's glucose units ("mg/dl" or "mmol", in any spelling <see cref="V4Models.GlucoseUnits.Parse"/> reads); mmol values are converted to mg/dL.</param>
    /// <returns>A list of <see cref="V4Models.ScheduleEntry"/> with <c>Value</c> in mg/dL per unit.</returns>
    internal static List<V4Models.ScheduleEntry> ConvertSensitivityValues(List<TimeValue> timeValues, string? units)
    {
        var toMgdl = V4Models.GlucoseUnits.Parse(units) == V4Models.GlucoseUnit.Mmol
            ? (Func<double, double>)(value => Math.Round(value * GlucoseConstants.MgdlPerMmol))
            : value => value;

        return timeValues.Select(tv =>
        {
            tv.EnsureTimeAsSeconds();
            return new V4Models.ScheduleEntry
            {
                Time = tv.Time,
                Value = toMgdl(tv.Value),
                TimeAsSeconds = tv.TimeAsSeconds,
            };
        }).ToList();
    }

    /// <summary>
    /// Merges the separate low- and high-target <see cref="TimeValue"/> lists into one list of
    /// <see cref="V4Models.TargetRangeEntry"/> records, with an entry at each time of day either list starts a
    /// block at. Each holds the low and the high in force then, each list read on its own as Nightscout reads it.
    /// Without a high list the low is the high too; without a low list there is no target.
    /// </summary>
    /// <remarks>
    /// Nightscout profile target ranges are stored in the profile's display units, but the V4
    /// <see cref="V4Models.TargetRangeEntry"/> contract is mg/dL — every reader (alert engine,
    /// <c>TargetRangeResolver</c>, report statistics) compares against mg/dL. mmol profiles are
    /// therefore normalised to mg/dL here at write time, so no reader has to know the source units.
    /// A mmol store whose targets come out above any real target is a client's stale copy carrying
    /// mg/dL labelled mmol, and is stored with that conversion undone
    /// (<see cref="UndoRepeatedTargetConversions"/>). Its ISF is not: a correct mmol ISF can convert to
    /// the same numbers.
    /// </remarks>
    /// <param name="lows">The low-target time-value entries from the profile store.</param>
    /// <param name="highs">The high-target time-value entries from the profile store.</param>
    /// <param name="units">The profile's glucose units ("mg/dl" or "mmol", in any spelling <see cref="V4Models.GlucoseUnits.Parse"/> reads); mmol values are converted to mg/dL.</param>
    /// <returns>A merged list of <see cref="V4Models.TargetRangeEntry"/> with <c>Low</c> and <c>High</c> fields in mg/dL.</returns>
    internal static List<V4Models.TargetRangeEntry> MergeTargets(List<TimeValue> lows, List<TimeValue> highs, string? units) =>
        MergeTargets(lows, highs, units, out _);

    /// <param name="lows">The low-target time-value entries from the profile store.</param>
    /// <param name="highs">The high-target time-value entries from the profile store.</param>
    /// <param name="units">The profile's glucose units ("mg/dl" or "mmol", in any spelling <see cref="V4Models.GlucoseUnits.Parse"/> reads); mmol values are converted to mg/dL.</param>
    /// <param name="undone">Whether an extra conversion was undone.</param>
    internal static List<V4Models.TargetRangeEntry> MergeTargets(
        List<TimeValue> lows, List<TimeValue> highs, string? units, out bool undone)
    {
        var merged = MergeTargetsConverted(lows, highs, units);
        var targets = V4Models.GlucoseUnits.Parse(units) == V4Models.GlucoseUnit.Mmol ? UndoRepeatedTargetConversions(merged) : merged;
        undone = !ReferenceEquals(targets, merged);
        return targets;
    }

    private static List<V4Models.TargetRangeEntry> MergeTargetsConverted(List<TimeValue> lows, List<TimeValue> highs, string? units)
    {
        var toMgdl = V4Models.GlucoseUnits.Parse(units) == V4Models.GlucoseUnit.Mmol
            ? (Func<double, double>)(value => Math.Round(value * GlucoseConstants.MgdlPerMmol))
            : value => value;
        if (lows.Count == 0)
            return [];
        if (highs.Count == 0)
            highs = lows;

        return [.. lows.Concat(highs)
            .Select(tv =>
            {
                tv.EnsureTimeAsSeconds();
                return tv;
            })
            .DistinctBy(SecondsOf)
            .OrderBy(SecondsOf)
            .Select(start => new V4Models.TargetRangeEntry
            {
                Time = start.Time,
                Low = toMgdl(ValueAt(lows, SecondsOf(start))),
                High = toMgdl(ValueAt(highs, SecondsOf(start))),
                TimeAsSeconds = start.TimeAsSeconds,
            })];

        static int SecondsOf(TimeValue tv) => V4Models.ScheduleEntryTime.SecondsOf(tv.TimeAsSeconds, tv.Time);

        static double ValueAt(List<TimeValue> list, int seconds)
        {
            V4Models.ScheduleEntryTime.TryEntryAt(list, seconds, SecondsOf, out var inForce);
            return inForce.Value;
        }
    }

    /// <summary>
    /// Converts a stored mg/dL glucose value back to the profile's display units: the inverse of the
    /// write-time normalisation in <see cref="ConvertSensitivityValues"/> and <see cref="MergeTargets(List{TimeValue}, List{TimeValue}, string)"/>.
    /// mmol values are rounded to one decimal place, the precision Nightscout profiles use. mg/dL values
    /// are not rounded, which <see cref="V4Models.GlucoseUnits.FromMgdl"/> does to a whole number: an
    /// ISF of 45.5 reads back as 45.5.
    /// </summary>
    internal static double FromMgdl(double mgdl, string? units) =>
        V4Models.GlucoseUnits.Parse(units) == V4Models.GlucoseUnit.Mmol ? ScaledRounding.Round(mgdl / GlucoseConstants.MgdlPerMmol, 1) : mgdl;

    /// <summary>The highest stored mg/dL target one mmol conversion of a real target reaches (22.2 mmol/L).</summary>
    internal const double MaxSingleConversionMgdl = 400;

    private const int MaxRepeatedConversions = 4;

    /// <summary>
    /// Mmol targets that took the mmol-to-mg/dL conversion more than once, undone: <c>round(v / 18.0182)</c>
    /// per extra conversion while every target exceeds <see cref="MaxSingleConversionMgdl"/>, each step
    /// only when every value is <c>round(m * 18.0182)</c> of a whole <c>m</c>. Migration
    /// <c>RepairDoubleConvertedMmolProfiles</c> applies the same rule to stored rows.
    /// </summary>
    /// <returns>The targets undone, or as given when there is nothing it can undo.</returns>
    internal static List<V4Models.TargetRangeEntry> UndoRepeatedTargetConversions(
        List<V4Models.TargetRangeEntry> targets)
    {
        var current = targets;
        var steps = 0;
        while (current.Count > 0
               && current.Min(t => Math.Min(t.Low, t.High)) > MaxSingleConversionMgdl
               && steps < MaxRepeatedConversions)
        {
            if (!current.All(t => IsConversionImage(t.Low) && IsConversionImage(t.High)))
                return targets;

            current = current.Select(t => new V4Models.TargetRangeEntry
            {
                Time = t.Time,
                Low = UndoConversion(t.Low),
                High = UndoConversion(t.High),
                TimeAsSeconds = t.TimeAsSeconds,
            }).ToList();
            steps++;
        }

        return steps > 0 && current.Max(t => Math.Max(t.Low, t.High)) <= MaxSingleConversionMgdl
            ? current
            : targets;
    }

    private static double UndoConversion(double mgdl) =>
        Math.Round(mgdl / GlucoseConstants.MgdlPerMmol, MidpointRounding.AwayFromZero);

    private static bool IsConversionImage(double mgdl) =>
        Math.Abs(UndoConversion(mgdl) * GlucoseConstants.MgdlPerMmol - mgdl) <= 0.5;

    #endregion

    /// <inheritdoc />
    public async Task<V4Models.InvalidatingDecomposition<Profile>> ReplaceBatchAsync(
        IReadOnlyList<Profile> profiles, WriteOrigin origin, RemoteControlStamp stamp, CancellationToken ct = default)
    {
        var result = new V4Models.InvalidatingDecomposition<Profile>();
        if (!profiles.Any(p => p.IsValid == false))
        {
            await ReplaceWritingAsync(profiles, origin, stamp, result, read: null, ct);
            return result;
        }

        var (writing, stored) = await SettleInvalidAsync(profiles, origin, result, ct);
        await ReplaceWritingAsync(writing, origin, stamp, result, stored, ct);
        return result;
    }

    /// <summary>
    /// The one replace rule: of the versions of a document sent together only the last that carries a store
    /// is decomposed, and once every one of its stores is written the stored stores it no longer carries are
    /// soft-deleted. The versions it supersedes are recorded as such (<see cref="V4Models.InvalidatingDecomposition{TRecord}.Superseded"/>),
    /// and refused when it is.
    /// </summary>
    /// <remarks>
    /// A row that does not carry the <c>"{_id}:{storeName}"</c> key (a v4 row served under its own id)
    /// is first keyed under it, with its schedules, so the upsert updates it in place rather than
    /// inserting a copy beside it. Dropped stores are soft-deleted rather than the whole document
    /// deleted and rewritten: the recreation guard would then refuse every store it rewrote. A document
    /// one of whose stores was refused (a user deleted that identity) deletes nothing.
    /// </remarks>
    private async Task ReplaceWritingAsync(
        IReadOnlyList<Profile> profiles, WriteOrigin origin, RemoteControlStamp stamp,
        V4Models.InvalidatingDecomposition<Profile> result, StoredRows? read, CancellationToken ct)
    {
        var documents = profiles
            .Where(profile => profile.Id is not null)
            .GroupBy(profile => profile.Id!, StringComparer.Ordinal)
            .Select(document => (
                Id: document.Key,
                Written: document.LastOrDefault(CarriesWritableStore),
                All: document.ToList()))
            .ToList();
        foreach (var document in documents)
        {
            var kept = document.Written ?? document.All[^1];
            foreach (var superseded in document.All.Where(profile => !ReferenceEquals(profile, kept)))
                result.AddSuperseded(superseded);
        }

        var versions = documents.Where(document => document.Written is not null).ToList();
        var carried = versions.ToDictionary(
            document => document.Id,
            document => document.Written!.Store.Keys
                .Where(store => !IsProfileSwitchStoreName(store))
                .Select(store => LegacyIdCase.DocumentKey(document.Id, store))
                .ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);

        var replacing = versions.Select(document => document.Written!).ToList();
        var unwritable = documents.Where(document => document.Written is null).ToList();
        if (unwritable.Count > 0)
        {
            var kept = unwritable.Select(document => document.All[^1]).ToList();
            read ??= await ReadStoredAsync([.. kept, .. replacing], ct);
            var deleted = await UserDeletedDocumentsAsync(kept, read, ct);
            foreach (var document in unwritable.Where(document => deleted.Contains(document.Id)))
            {
                foreach (var version in document.All)
                    result.AddRefused(version);
            }
        }

        if (replacing.Count == 0)
            return;

        var stored = (read ?? await ReadStoredAsync(replacing, ct))
            .Where(document => carried.ContainsKey(document.Key))
            .ToDictionary(document => document.Key, document => document.Value);
        var changes = new ScheduleChanges();
        await FollowingAsync(await BeginMovesAsync(replacing, stored, ct), changes, async () =>
        {
            foreach (var (documentId, rows) in stored)
            {
                await KeyUnderDocumentAsync([.. rows.Where(row => !IsKeyedUnder(row, documentId))], documentId, origin, ct);
            }

            await DecomposeBatchAsync(replacing, origin, stamp, result, changes, stored, ct);
            foreach (var document in versions.Where(document => result.Refused.Contains(document.Written!)))
            {
                foreach (var superseded in document.All.Where(profile => !ReferenceEquals(profile, document.Written)))
                    result.AddRefused(superseded);
            }

            var changed = result.CreatedRecords.Concat(result.UpdatedRecords)
                .OfType<V4Models.TherapySettings>()
                .Select(row => row.LegacyId)
                .ToHashSet(StringComparer.Ordinal);
            changes.LoopSettings.AddRange(stored.Values.SelectMany(rows => rows)
                .Where(row => changed.Contains(row.LegacyId))
                .Select(row => row.Timestamp));
            var written = result.StoredRecords.OfType<V4Models.TherapySettings>()
                .Select(row => row.LegacyId)
                .ToHashSet(StringComparer.Ordinal);
            var replaced = carried
                .Where(document => document.Value.All(written.Contains))
                .Select(document => document.Key)
                .ToHashSet(StringComparer.Ordinal);

            using (SystemAttributedBatchWrites(_auditContext))
            {
                foreach (var (documentId, rows) in stored.Where(document => replaced.Contains(document.Key)))
                {
                    foreach (var dropped in rows.Where(row => !carried[documentId].Contains(row.LegacyId!)))
                    {
                        changes.Versions.Add((dropped.ProfileName, dropped.Timestamp));
                        changes.LoopSettings.Add(dropped.Timestamp);
                        await _therapySettingsRepo.DeleteByLegacyIdAsync(dropped.LegacyId!, origin, ct);
                        await _basalScheduleRepo.DeleteByLegacyIdAsync(dropped.LegacyId!, origin, ct);
                        await _carbRatioScheduleRepo.DeleteByLegacyIdAsync(dropped.LegacyId!, origin, ct);
                        await _sensitivityScheduleRepo.DeleteByLegacyIdAsync(dropped.LegacyId!, origin, ct);
                        await _targetRangeScheduleRepo.DeleteByLegacyIdAsync(dropped.LegacyId!, origin, ct);
                    }
                }
            }
        });
    }

    /// <inheritdoc />
    /// <remarks>
    /// Once its rows are read the delete runs to its end: a repeat would not find the versions a request that ended
    /// part way had deleted, and would follow nothing for them.
    /// </remarks>
    public async Task<int> DeleteDocumentAsync(string documentId, WriteOrigin origin, CancellationToken ct = default)
    {
        var rows = await _therapySettingsRepo.GetDocumentRowsAsync(documentId, ct);
        var unkeyed = rows.Where(row => !IsKeyedUnder(row, documentId)).ToList();

        var deleted = await DeleteByLegacyIdAsync(documentId, origin, CancellationToken.None);
        deleted += await DeleteSiblingsAsync(_basalScheduleRepo, unkeyed, origin, CancellationToken.None);
        deleted += await DeleteSiblingsAsync(_carbRatioScheduleRepo, unkeyed, origin, CancellationToken.None);
        deleted += await DeleteSiblingsAsync(_sensitivityScheduleRepo, unkeyed, origin, CancellationToken.None);
        deleted += await DeleteSiblingsAsync(_targetRangeScheduleRepo, unkeyed, origin, CancellationToken.None);
        foreach (var row in unkeyed)
        {
            await _therapySettingsRepo.DeleteAsync(row.Id, origin, CancellationToken.None);
            deleted++;
        }

        if (deleted > 0)
        {
            var changes = new ScheduleChanges();
            changes.Versions.AddRange(rows.Select(r => (r.ProfileName, r.Timestamp)));
            changes.LoopSettings.AddRange(rows.Select(r => r.Timestamp));
            await FollowAsync(changes);
        }
        return deleted;
    }

    private static bool IsKeyedUnder(V4Models.TherapySettings row, string documentId) =>
        row.LegacyId?.StartsWith(LegacyIdCase.DocumentKey(documentId, string.Empty), StringComparison.Ordinal) == true;

    /// <summary>
    /// Keys each of the unkeyed settings <paramref name="rows"/>, and the schedules
    /// <see cref="SiblingsAsync"/> finds for it, under <c>"{documentId}:{profileName}"</c>.
    /// </summary>
    private async Task KeyUnderDocumentAsync(
        IReadOnlyList<V4Models.TherapySettings> rows, string documentId, WriteOrigin origin, CancellationToken ct)
    {
        if (rows.Count == 0)
            return;

        await KeySiblingsAsync(_basalScheduleRepo, rows, documentId, origin, ct);
        await KeySiblingsAsync(_carbRatioScheduleRepo, rows, documentId, origin, ct);
        await KeySiblingsAsync(_sensitivityScheduleRepo, rows, documentId, origin, ct);
        await KeySiblingsAsync(_targetRangeScheduleRepo, rows, documentId, origin, ct);
        foreach (var row in rows)
        {
            row.LegacyId = LegacyIdCase.DocumentKey(documentId, row.ProfileName);
            await _therapySettingsRepo.UpdateAsync(row.Id, row, origin, ct);
        }
    }

    private static async Task KeySiblingsAsync<TRecord>(
        IProfileScopedRepository<TRecord> repository, IReadOnlyList<V4Models.TherapySettings> rows, string documentId,
        WriteOrigin origin, CancellationToken ct)
        where TRecord : class, V4Models.IV4Record, V4Models.IProfileScoped
    {
        foreach (var (row, siblings) in await SiblingsAsync(repository, rows, ct))
        {
            foreach (var sibling in siblings)
            {
                sibling.LegacyId = LegacyIdCase.DocumentKey(documentId, row.ProfileName);
                await repository.UpdateAsync(sibling.Id, sibling, origin, ct);
            }
        }
    }

    private static async Task<int> DeleteSiblingsAsync<TRecord>(
        IProfileScopedRepository<TRecord> repository, IReadOnlyList<V4Models.TherapySettings> rows,
        WriteOrigin origin, CancellationToken ct)
        where TRecord : class, V4Models.IV4Record, V4Models.IProfileScoped
    {
        var deleted = 0;
        foreach (var (_, siblings) in await SiblingsAsync(repository, rows, ct))
        {
            foreach (var sibling in siblings)
                await repository.DeleteAsync(sibling.Id, origin, ct);
            deleted += siblings.Count;
        }
        return deleted;
    }

    /// <summary>
    /// The schedules that belong to each unkeyed settings row and to no other: those sharing its
    /// correlation id and profile name, or its exact legacy id, read for every row in one query by
    /// correlation id and one by legacy id. A schedule the projection reaches only by profile name may
    /// be shared with another row, so it is left alone.
    /// </summary>
    private static async Task<List<(V4Models.TherapySettings Row, List<TRecord> Siblings)>> SiblingsAsync<TRecord>(
        IProfileScopedRepository<TRecord> repository, IReadOnlyList<V4Models.TherapySettings> rows, CancellationToken ct)
        where TRecord : class, V4Models.IV4Record, V4Models.IProfileScoped
    {
        if (rows.Count == 0)
            return [];

        var correlationIds = rows.Select(row => row.CorrelationId).OfType<Guid>().Distinct().ToList();
        var byCorrelation = correlationIds.Count == 0
            ? []
            : (await repository.GetByCorrelationIdsAsync(correlationIds, ct)).ToList();
        var legacyIds = rows.Select(row => row.LegacyId).Where(id => !string.IsNullOrEmpty(id)).OfType<string>().Distinct().ToList();
        var byLegacyId = legacyIds.Count == 0
            ? []
            : (await repository.GetByLegacyIdsAsync(legacyIds, ct)).ToList();

        return
        [
            .. rows.Select(row =>
            {
                var siblings = byCorrelation
                    .Where(s => row.CorrelationId is { } correlationId && s.CorrelationId == correlationId && s.ProfileName == row.ProfileName)
                    .ToList();
                foreach (var byLegacy in byLegacyId.Where(s => s.LegacyId == row.LegacyId && s.ProfileName == row.ProfileName))
                {
                    if (siblings.All(s => s.Id != byLegacy.Id))
                        siblings.Add(byLegacy);
                }
                return (row, siblings);
            }),
        ];
    }

    /// <inheritdoc />
    public async Task<int> DeleteByLegacyIdAsync(string legacyId, WriteOrigin origin, CancellationToken ct = default)
    {
        var prefix = LegacyIdCase.DocumentKey(legacyId, string.Empty);
        var deleted = 0;

        deleted += await _therapySettingsRepo.DeleteByLegacyIdPrefixAsync(prefix, origin, ct);
        deleted += await _basalScheduleRepo.DeleteByLegacyIdPrefixAsync(prefix, origin, ct);
        deleted += await _carbRatioScheduleRepo.DeleteByLegacyIdPrefixAsync(prefix, origin, ct);
        deleted += await _sensitivityScheduleRepo.DeleteByLegacyIdPrefixAsync(prefix, origin, ct);
        deleted += await _targetRangeScheduleRepo.DeleteByLegacyIdPrefixAsync(prefix, origin, ct);

        if (deleted > 0)
            Logger.LogDebug("Deleted {Count} V4 records for legacy profile {LegacyId}", deleted, legacyId);

        return deleted;
    }
}
