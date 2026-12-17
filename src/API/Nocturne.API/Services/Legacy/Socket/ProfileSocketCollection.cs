using System.Text.Json.Nodes;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>
/// The <c>profile</c> collection. A new profile with the <c>NSCLIENT_ID</c> of a stored one, or
/// with none and the same <c>startDate</c>, replaces that one in place and keeps its <c>_id</c>, as
/// upstream's socket <c>dbAdd</c> replaces it.
/// </summary>
/// <remarks>
/// Reads the documents as stored (<see cref="IProfileProjectionService.GetStoredProfileByIdAsync"/>): a
/// <c>dbUpdate</c> merges into what it read and writes the whole document back.
/// </remarks>
public sealed class ProfileSocketCollection(
    IProfileProjectionService profiles, IProfileWriteService writes, IDocumentProcessingService processing)
    : LegacySocketCollection<Profile>
{
    /// <summary>More profile documents than an instance keeps, so every stored one is compared.</summary>
    private const int AllProfiles = 10_000;

    public override string Name => "profile";

    protected override Profile Prepare(Profile record)
    {
        processing.PurifyDocument(record);
        return record;
    }

    protected override void PrepareChange(Profile record, IReadOnlyCollection<string> named, bool retimed) =>
        processing.SanitizeNamed(record, named);

    protected override async Task<IReadOnlyList<Profile>> GetAsync(string id, CancellationToken cancellationToken) =>
        NoneOrOne(await profiles.GetStoredProfileByIdAsync(id, cancellationToken));

    protected override async Task<IReadOnlyList<Profile>> CreateAsync(Profile record, CancellationToken cancellationToken) =>
        Stored(await writes.CreateProfilesAsync([record], cancellationToken));

    protected override async Task<bool> UpdateAsync(string id, Profile record, CancellationToken cancellationToken) =>
        await writes.UpdateProfileAsync(id, record, cancellationToken) is not null;

    protected override Task DeleteAsync(string id, CancellationToken cancellationToken) =>
        writes.DeleteProfileAsync(id, cancellationToken);

    protected override void SetId(Profile record, string id) => record.Id = id;

    protected override async Task<IReadOnlyList<LegacySocketStored>?> DeduplicateAsync(
        Profile record, JsonObject document, CancellationToken cancellationToken)
    {
        var nsClientId = NsClientIdOf(record);
        if (nsClientId is null && string.IsNullOrEmpty(record.StartDate))
            return null;

        var stored = await profiles.GetStoredProfilesAsync(AllProfiles, ct: cancellationToken);
        var match = stored.FirstOrDefault(candidate => nsClientId is null
            ? candidate.StartDate == record.StartDate
            : NsClientIdOf(candidate) == nsClientId);
        if (match?.Id is not { } id)
            return null;

        record.Id = id;
        return await writes.UpdateProfileAsync(id, record, cancellationToken) is { } replaced
            ? [Written(replaced.Saved)]
            : [];
    }

    private static string? NsClientIdOf(Profile profile) => KeptField.AnyKindAsText(profile.NsClientId);
}
