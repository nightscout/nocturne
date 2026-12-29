using Nocturne.API.Services.Uploads;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// Write-only domain service for profile data operations. Decomposes profiles directly
/// into V4 granular records via <see cref="IProfileDecomposer"/>, publishes each document it wrote
/// (<see cref="IRecordChangePublisher"/>), and notifies listeners via <see cref="IDataEventSink{T}"/>.
/// </summary>
/// <remarks>
/// A document is written as one row per table per store, each table its own commit, so the rows are
/// not announced as a document: a client rebuilding one after each commit would see a store that is
/// half the old document and half the new. The document is published once, after its last write, as
/// a read serves it, so its <c>_id</c>, stores and <c>defaultProfile</c> are the ones a client then
/// reads. A document stored under its id before the write is announced as updated, and one that was not as
/// created. A delete publishes the document as it was stored before the delete, without the remote-control
/// registration a read lays over the newest one (<see cref="IProfileProjectionService.GetStoredProfileByIdAsync"/>),
/// which a document leaving the collection no longer serves; that read also spares ranking every document once
/// per document deleted. The documents a write created or updated are read back in one batch, which ranks them once.
/// </remarks>
/// <seealso cref="IProfileWriteService"/>
public class ProfileWriteService : IProfileWriteService
{
    private readonly IProfileDecomposer _decomposer;
    private readonly IProfileProjectionService _projection;
    private readonly ITherapySettingsRepository _therapySettings;
    private readonly IRecordChangePublisher _changes;
    private readonly IDataEventSink<Profile> _events;
    private readonly IDocumentProcessingService _processing;
    private readonly ILogger<ProfileWriteService> _logger;
    private readonly IRejectedUploadRecorder? _rejected;
    private readonly IUpstreamDeletion<Profile>? _upstreamDeletion;

    public ProfileWriteService(
        IProfileDecomposer decomposer,
        IProfileProjectionService projection,
        ITherapySettingsRepository therapySettings,
        IRecordChangePublisher changes,
        IDataEventSink<Profile> events,
        IDocumentProcessingService processing,
        ILogger<ProfileWriteService> logger,
        IRejectedUploadRecorder? rejected = null,
        IUpstreamDeletion<Profile>? upstreamDeletion = null
    )
    {
        _decomposer = decomposer;
        _projection = projection;
        _therapySettings = therapySettings;
        _changes = changes;
        _events = events;
        _processing = processing;
        _logger = logger;
        _rejected = rejected;
        _upstreamDeletion = upstreamDeletion;
    }

    /// <inheritdoc />
    // NIGHTSCOUT-COMPAT: Nightscout 15.0.9 refuses a profile whose _id is stored (lib/server/profile.js create,
    // lib/server/websocket.js storeIdAsObjectId). A create here replaces that profile, since a client
    // that sends its document back under its _id means the document it sends to be the stored one.
    public Task<BulkWrite<Profile>> CreateProfilesAsync(
        IEnumerable<Profile> profiles,
        CancellationToken cancellationToken = default
    )
    {
        var sent = profiles.ToList();
        foreach (var profile in sent)
            RefuseTooLarge(profile);
        return WriteAsync(sent, RemoteControlStamp.Received, resolveServedIds: true, cancellationToken);
    }

    /// <exception cref="InputRefusedException"><paramref name="profile"/> is over <see cref="ProfileStoreLimits"/>.</exception>
    private static void RefuseTooLarge(Profile profile)
    {
        if (ProfileStoreLimits.RefusalOf(profile) is { } reason)
            throw new InputRefusedException(reason);
    }

    /// <inheritdoc />
    public Task<BulkWrite<Profile>> ReplaceProfilesAsync(
        IEnumerable<Profile> profiles,
        RemoteControlStamp stamp,
        CancellationToken cancellationToken = default
    )
    {
        // Refusing here would end the sync for every other document, on each run.
        var written = new List<Profile>();
        foreach (var profile in profiles)
        {
            if (ProfileStoreLimits.RefusalOf(profile) is { } reason)
                _logger.LogWarning("Profile {Id} from {Source} was not stored: {Reason}", profile.Id, profile.DataSource, reason);
            else
                written.Add(profile);
        }

        return WriteAsync(written, stamp, resolveServedIds: false, cancellationToken);
    }

    /// <summary>
    /// Replaces the stored document of each profile's id (<see cref="IProfileDecomposer.ReplaceBatchAsync"/>).
    /// A caller sending documents read from the API names them by the id they were served under, so
    /// <paramref name="resolveServedIds"/> resolves each id as an update does (<see cref="ResolveIdsAsync"/>).
    /// </summary>
    private async Task<BulkWrite<Profile>> WriteAsync(
        IEnumerable<Profile> profiles,
        RemoteControlStamp stamp,
        bool resolveServedIds,
        CancellationToken cancellationToken
    )
    {
        var profileList = profiles.ToList();
        _processing.PurifyDocuments(profileList);
        (profileList, var refused) = UnstorableText.Split(profileList, p => UnstorableText.ReasonFor(p) ?? StampReasonFor(p, stamp));
        await UnstorableText.RecordAsync(refused, UnstorableText.Of, _rejected);

        if (resolveServedIds)
            await ResolveIdsAsync(profileList, cancellationToken);

        foreach (var profile in profileList)
        {
            if (string.IsNullOrEmpty(profile.Id))
            {
                profile.Id = Guid.CreateVersion7().ToString();
            }
        }

        var named = await ReadNamedAsync(profileList, cancellationToken);

        var result = await _decomposer.ReplaceBatchAsync(profileList, WriteOrigin.Live, stamp, cancellationToken);
        var (_, invalidated) = await SettleAsync(profileList, result, named, cancellationToken);

        // NIGHTSCOUT-COMPAT: Nightscout 15.0.9 stores a document whatever its stores. Here one with none to write
        // is left out of what a create answers, since the client would be told its document was stored when nothing
        // was; a caller sending a single document answers 400 for the empty echo, as a PUT of it does. A document
        // refused as a deleted one stays in it, which a caller answers as a deduplication.
        return new BulkWrite<Profile>(profileList.Where(p => !IsUnwritten(p) || result.Refused.Contains(p)).ToList(), result.Refused.Count)
        {
            Invalidated = invalidated,
            Rejected = refused,
        };
    }

    /// <summary>Why the time a copied document's remote-control fields count as written at refuses it, or null.</summary>
    private static string? StampReasonFor(Profile profile, RemoteControlStamp stamp) =>
        stamp == RemoteControlStamp.DocumentTime && profile.IsValid != false
            ? RepresentableInstant.RefusalOf(profile.SrvModified ?? 0)
            : null;

    /// <inheritdoc />
    // NIGHTSCOUT-COMPAT: Nightscout 15.0.9's v1 PUT saves the sent document as it is, whatever its isValid. Here
    // isValid: false settles as a create settles it (SettleInvalidAsync): the stored document is deleted.
    // NIGHTSCOUT-COMPAT: Nightscout saves a document whatever its stores. Here one with none to write answers
    // 400, since saving it would tell a client its document was stored when nothing was; that holds for
    // isValid: false too, so such a PUT deletes nothing, where the POST of the same body deletes the document.
    public async Task<ProfileUpdate?> UpdateProfileAsync(
        string id,
        Profile profile,
        CancellationToken cancellationToken = default
    )
    {
        if (!ProfileDecomposer.CarriesWritableStore(profile))
            return new ProfileUpdate(profile, null, NothingToWrite: true);
        RefuseTooLarge(profile);

        profile.Id = id;
        await ResolveIdsAsync([profile], cancellationToken);
        await UnstorableText.RefuseEditAsync(profile, UnstorableText.ReasonFor, UnstorableText.Of, _rejected);

        var named = await ReadNamedAsync([profile], cancellationToken);

        var result = await _decomposer.ReplaceBatchAsync([profile], WriteOrigin.Live, RemoteControlStamp.Received, cancellationToken);
        if (result.Refused.Contains(profile))
            return null;

        var (readBack, _) = await SettleAsync([profile], result, named, cancellationToken);

        return new ProfileUpdate(profile, readBack.FirstOrDefault());
    }

    /// <summary>
    /// Announces what <paramref name="result"/> did to <paramref name="profiles"/>: the documents it wrote, read
    /// back and published and sent to the event sink as stored, as updated when <paramref name="named"/> holds a
    /// document stored under their id before the write and as created when it holds none, and the documents it
    /// deleted for <c>isValid: false</c>, published as they were stored, each with its event.
    /// </summary>
    /// <returns>The written documents as a read serves them, and the profiles that were deleted.</returns>
    private async Task<(IReadOnlyList<Profile> ReadBack, List<Profile> Invalidated)> SettleAsync(
        List<Profile> profiles,
        InvalidatingDecomposition<Profile> result,
        IReadOnlyDictionary<Profile, Profile> named,
        CancellationToken cancellationToken)
    {
        var written = profiles.Where(p => p.IsValid != false && ProfileDecomposer.CarriesWritableStore(p) && !result.Refused.Contains(p) && !result.Superseded.Contains(p)).ToList();
        var invalidated = profiles.Where(result.Invalidated.Contains).ToList();
        var readBack = await ReadBackAsync(written);
        var deleted = invalidated.Select(p => named.GetValueOrDefault(p)).OfType<Profile>().ToList();
        var created = readBack.Where(r => !named.ContainsKey(r.Written)).Select(r => r.Stored).ToList();
        var updated = readBack.Where(r => named.ContainsKey(r.Written)).Select(r => r.Stored).ToList();

        await PublishAsync(created: created, updated: updated, deleted: deleted);

        foreach (var profile in updated)
            await _events.OnUpdatedAsync(profile, cancellationToken);

        if (created.Count > 0)
            await _events.OnCreatedAsync(created, cancellationToken);

        if (invalidated.Count > 0)
            await _events.OnDeletedAsync(null, cancellationToken);

        return ([.. readBack.Select(r => r.Stored)], invalidated);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteProfileAsync(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        var documentId = (await _projection.ResolveDocumentIdsAsync([id], cancellationToken)).GetValueOrDefault(id, id);
        var stored = await _projection.GetStoredProfileByIdAsync(documentId, cancellationToken);
        var deleted = await _upstreamDeletion.AroundAsync(
            documentId,
            () => _decomposer.DeleteDocumentAsync(documentId, WriteOrigin.Live, cancellationToken),
            count => count > 0,
            cancellationToken) > 0;

        if (deleted)
        {
            await PublishAsync(deleted: stored is null ? [] : [stored]);
            await _events.OnDeletedAsync(null, cancellationToken);
        }

        return deleted;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Once the documents to delete are chosen the deletes run to the end, so a request dropped
    /// part way leaves no half-pruned collection behind.
    /// </remarks>
    public async Task<int> PruneProfilesAsync(
        int keep,
        CancellationToken cancellationToken = default
    )
    {
        var documentIds = await _therapySettings.GetDocumentIdsAsync(cancellationToken);

        var pruned = documentIds.Skip(keep).ToList();
        var stored = await ReadStoredAsync(pruned);
        var deleted = new List<Profile>();
        var count = 0;
        foreach (var id in pruned)
        {
            if (await _decomposer.DeleteDocumentAsync(id, WriteOrigin.Live, CancellationToken.None) > 0)
            {
                count++;
                if (stored.TryGetValue(id, out var profile))
                    deleted.Add(profile);
            }
        }

        if (count > 0)
        {
            await PublishAsync(deleted: deleted);
            await _events.OnDeletedAsync(null, CancellationToken.None);
        }

        return count;
    }

    /// <summary>
    /// Gives each of <paramref name="profiles"/> that names a document the id of that document
    /// (<see cref="IProfileProjectionService.ResolveDocumentIdsAsync"/>), so documents that resolve to one
    /// are versions of it, and one that names none keeps the id it was sent with.
    /// </summary>
    private async Task ResolveIdsAsync(IReadOnlyList<Profile> profiles, CancellationToken cancellationToken)
    {
        var named = profiles.Select(p => p.Id).Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).ToList();
        if (named.Count == 0)
            return;

        var resolved = await _projection.ResolveDocumentIdsAsync(named, cancellationToken);
        foreach (var profile in profiles)
        {
            if (profile.Id is { Length: > 0 } id && resolved.TryGetValue(id, out var documentId))
                profile.Id = documentId;
        }
    }

    /// <summary>
    /// Whether <paramref name="profile"/> has no store to write and is not sent to delete one
    /// (<see cref="ProfileDecomposer.CarriesWritableStore"/>), so a write of it stores nothing.
    /// </summary>
    private static bool IsUnwritten(Profile profile) =>
        profile.IsValid != false && !ProfileDecomposer.CarriesWritableStore(profile);

    /// <summary>
    /// The stored document each of <paramref name="profiles"/> names, read before a write replaces or deletes it,
    /// under every profile sent under that id; a profile naming none is absent. Keyed by the profile, since the
    /// write moves a profile's id to the document it resolves to.
    /// </summary>
    private async Task<Dictionary<Profile, Profile>> ReadNamedAsync(
        IReadOnlyList<Profile> profiles, CancellationToken cancellationToken)
    {
        var asked = profiles.Select(p => p.Id!).Distinct(StringComparer.Ordinal).ToList();
        var named = new Dictionary<Profile, Profile>(ReferenceEqualityComparer.Instance);
        if (asked.Count == 0)
            return named;

        var stored = await _projection.GetStoredProfilesByIdAsync(asked, cancellationToken);
        foreach (var profile in profiles)
        {
            if (stored.TryGetValue(profile.Id!, out var document))
                named[profile] = document;
        }

        return named;
    }

    /// <summary>
    /// Each document as a read now serves it, with the remote-control registration, read in one batch
    /// (<see cref="IProfileProjectionService.GetProfilesByIdAsync"/>). One that cannot be read back is left
    /// out: a client told of it could not read what it was told. None is when the store fails, which a
    /// committed write is not to fail for.
    /// </summary>
    /// <returns>Each document with the profile it was written from.</returns>
    private async Task<IReadOnlyList<(Profile Written, Profile Stored)>> ReadBackAsync(IReadOnlyList<Profile> profiles)
    {
        if (profiles.Count == 0)
            return [];

        IReadOnlyDictionary<string, Profile> read;
        try
        {
            read = await _projection.GetProfilesByIdAsync([.. profiles.Select(p => p.Id!)], CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "Profiles {Ids} could not be read back to announce their write",
                string.Join(", ", profiles.Select(p => p.Id)));
            return [];
        }

        var served = new List<(Profile Written, Profile Stored)>(profiles.Count);
        foreach (var profile in profiles)
        {
            if (read.TryGetValue(profile.Id!, out var stored))
                served.Add((profile, stored));
            else
                _logger.LogWarning("Profile {Id} was written but cannot be read back to announce it", profile.Id);
        }

        return served;
    }

    /// <summary>
    /// The stored documents, read in one batch before a write that commits whatever the read does, or
    /// none when the store fails: the write is not to fail for an announcement.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, Profile>> ReadStoredAsync(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0)
            return new Dictionary<string, Profile>(StringComparer.Ordinal);

        try
        {
            return await _projection.GetStoredProfilesByIdAsync(ids, CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            // Stryker disable once Statement,String : a log line no behaviour depends on
            _logger.LogWarning(ex, "Profiles {Ids} could not be read to announce their write", string.Join(", ", ids));
            return new Dictionary<string, Profile>(StringComparer.Ordinal);
        }
    }

    /// <summary>Publishes the documents a committed write created, updated or deleted.</summary>
    /// <remarks>Uncancellable, as <see cref="RecordChangePublisherExtensions.PublishWrittenAsync"/>.</remarks>
    private Task PublishAsync(
        IReadOnlyList<Profile>? created = null,
        IReadOnlyList<Profile>? updated = null,
        IReadOnlyList<Profile>? deleted = null)
    {
        if ((created?.Count ?? 0) + (updated?.Count ?? 0) + (deleted?.Count ?? 0) == 0)
            return Task.CompletedTask;

        return _changes.PublishAsync(
            RecordsChanged.Of(WriteOrigin.Live, created, updated, deleted), CancellationToken.None);
    }
}
