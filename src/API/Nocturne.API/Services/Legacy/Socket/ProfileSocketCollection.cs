using System.Text.Json.Nodes;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>
/// The <c>profile</c> collection. A new profile with the <c>NSCLIENT_ID</c> of a stored one, or
/// with none and the same <c>startDate</c>, replaces that one in place and keeps its <c>_id</c>, as
/// upstream's socket <c>dbAdd</c> replaces it. One whose <c>_id</c> names a stored profile, or a stored one
/// it was served under, replaces that profile too, after the match by <c>NSCLIENT_ID</c> or <c>startDate</c>
/// has not found one. A match sent with <c>isValid: false</c> is created under the matched id, which deletes it.
/// </summary>
/// <remarks>
/// Reads the documents as stored (<see cref="IProfileProjectionService.GetStoredProfileByIdAsync"/>): a
/// <c>dbUpdate</c> merges into what it read and writes the whole document back.
/// </remarks>
public sealed class ProfileSocketCollection(
    IProfileProjectionService profiles, IProfileWriteService writes, IDocumentProcessingService processing,
    TimeProvider timeProvider)
    : LegacySocketCollection<Profile>
{
    /// <summary>More profile documents than an instance keeps, so every stored one is compared.</summary>
    private const int AllProfiles = 10_000;

    public override string Name => LegacySocketConditions.Profile;

    protected override Profile Prepare(Profile record)
    {
        processing.PurifyDocument(record);
        if (string.IsNullOrEmpty(record.CreatedAt) && RepresentableInstant.Holds(record.Date ?? 0))
            record.FillCreatedAt(timeProvider.GetUtcNow().UtcDateTime);
        return record;
    }

    protected override void PrepareChange(Profile record, IReadOnlyCollection<string> named, bool retimed) =>
        processing.SanitizeNamed(record, named);

    protected override async Task<IReadOnlyList<Profile>> GetAsync(string id, CancellationToken cancellationToken) =>
        NoneOrOne(await profiles.GetStoredProfileByIdAsync(id, cancellationToken));

    protected override async Task<IReadOnlyList<Profile>> CreateAsync(Profile record, CancellationToken cancellationToken) =>
        Stored(await writes.CreateProfilesAsync([record], cancellationToken));

    protected override async Task<bool> UpdateAsync(string id, Profile record, CancellationToken cancellationToken) =>
        await writes.UpdateProfileAsync(id, record, cancellationToken) is { NothingToWrite: false };

    protected override Task DeleteAsync(string id, CancellationToken cancellationToken) =>
        writes.DeleteProfileAsync(id, cancellationToken);

    protected override void SetId(Profile record, string id) => record.Id = id;

    protected override async Task<IReadOnlyList<LegacySocketStored>?> DeduplicateAsync(
        Profile record, JsonObject document, CancellationToken cancellationToken)
    {
        var id = await MatchedIdAsync(record, cancellationToken)
            ?? (SentId(document) is { } sent && (await GetAsync(sent, cancellationToken)).Count > 0 ? sent : null);
        if (id is null)
            return null;

        record.Id = id;
        if (record.IsValid == false)
            return [.. (await CreateAsync(record, cancellationToken)).Select(Written)];

        return await writes.UpdateProfileAsync(id, record, cancellationToken) is { NothingToWrite: false } replaced
            ? [Written(replaced.Saved)]
            : [];
    }

    /// <summary>The <c>_id</c> of the stored profile <paramref name="record"/> matches by <c>NSCLIENT_ID</c>, else by <c>startDate</c>.</summary>
    private async Task<string?> MatchedIdAsync(Profile record, CancellationToken cancellationToken)
    {
        var nsClientId = NsClientIdOf(record);
        if (nsClientId is null && string.IsNullOrEmpty(record.StartDate))
            return null;

        var startDate = RecordTime.FitUploaded(record.StartDate, ColumnLengths.TherapySettings.StartDate);
        var stored = await profiles.GetStoredProfilesAsync(AllProfiles, ct: cancellationToken);
        return stored.FirstOrDefault(candidate => nsClientId is null
            ? candidate.StartDate == startDate
            : NsClientIdOf(candidate) == nsClientId)?.Id;
    }

    private static string? NsClientIdOf(Profile profile) => KeptField.AnyKindAsText(profile.NsClientId);
}
