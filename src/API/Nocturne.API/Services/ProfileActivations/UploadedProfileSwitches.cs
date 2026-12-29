using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Devices;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ProfileActivations;

/// <summary>What a write of an uploaded switch came to.</summary>
public enum UploadedProfileSwitchOutcome
{
    Created,
    Updated,

    /// <summary>
    /// Nothing was written: the switch was stored as sent already, or the caller's history clamp hides the stored one,
    /// which stays as it is.
    /// </summary>
    Unchanged,

    Deleted,
    NotFound,

    /// <summary>The key is held by a switch the owner deleted, which its source may not upload again.</summary>
    DeletedByOwner,

    /// <summary>The key names an activation another kind of writer stored: a treatment's, a connector's or a person's.</summary>
    OwnedByAnother,

    /// <summary>The requested patient device is not one of the caller's.</summary>
    UnknownDevice,
}

public sealed record UploadedProfileSwitchResult(
    UploadedProfileSwitchOutcome Outcome, ProfileActivation? Activation = null, string? Problem = null);

/// <summary>
/// The profile switches an AID uploader sends through the V4 API: uploader-origin activations keyed by
/// the uploader's <c>(dataSource, syncIdentifier)</c>, as a connector's readings are keyed by theirs
/// (<see cref="ConnectorPublishing.MetadataPublisher.PublishProfileActivationsAsync"/>).
/// </summary>
/// <remarks>
/// They supersede and are superseded by the uploader's own switches only (<see cref="ProfileActivationSource"/>),
/// settled by <see cref="ProfileActivationWriter"/>, and apply as any activation of their phase does
/// (<see cref="ProfileActivationSelection"/>). No snapshot is captured: like a Profile Switch treatment
/// uploaded without <c>profileJson</c>, one resolves through the profile store by name, so a switch may
/// arrive before the profile it names.
///
/// They carry no legacy id, so the v1 and v3 treatments feeds never serve them, as they never serve a
/// connector's: an AAPS reading that feed imports every Profile Switch on it and would run another
/// system's switch (<see cref="NativeProfileSwitches"/>). The same uploader's switches posted as
/// treatments form another family, keyed by their <c>enteredBy</c> or <c>app</c>.
///
/// Each switch is planned against what was stored when it was read, so an uploader sends its switches
/// one at a time, as a connector's are published.
/// </remarks>
public sealed class UploadedProfileSwitches
{
    private readonly IProfileActivationRepository _activations;
    private readonly ProfileActivationWriter _writer;
    private readonly IPatientDeviceRepository _devices;
    private readonly IPatientDeviceStamper _stamper;

    public UploadedProfileSwitches(
        IProfileActivationRepository activations,
        ProfileActivationWriter writer,
        IPatientDeviceRepository devices,
        IPatientDeviceStamper stamper)
    {
        _activations = activations;
        _writer = writer;
        _devices = devices;
        _stamper = stamper;
    }

    /// <summary>
    /// Writes the switch, or updates in place the one <paramref name="request"/>'s key already names,
    /// and settles its neighbours. A switch stored as sent already is left alone, as is one the caller's history clamp
    /// hides, which is answered as sent.
    /// </summary>
    public async Task<UploadedProfileSwitchResult> UpsertAsync(UpsertProfileActivationRequest request, CancellationToken ct)
    {
        if (await _activations.IsHeldByAnotherWriterAsync(request.DataSource!, request.SyncIdentifier!, ct))
            return new(UploadedProfileSwitchOutcome.OwnedByAnother);

        var stored = await _activations.FindBySyncIdentifierAsync(request.DataSource!, request.SyncIdentifier!, ct);
        var activation = MapToModel(request, stored);

        if (await PatientDeviceAttribution.ApplyAsync(activation, request.PatientDeviceId, stored?.PatientDeviceId,
                _devices, _stamper, DeviceAttributionCategories.ProfileActivation, ct) is { } problem)
            return new(UploadedProfileSwitchOutcome.UnknownDevice, Problem: problem);

        if (stored is not null && Same(stored, activation))
            return new(UploadedProfileSwitchOutcome.Unchanged, stored);

        var created = false;
        ProfileActivation? leftAsStored = null;
        var written = await _writer.WriteAsync(activation, stored, async settled =>
        {
            try
            {
                var upsert = await _activations.UpsertAsync(settled, WriteOrigin.Live, ct);
                created = upsert.Created;
                if (upsert.LeftAsStored)
                    leftAsStored = upsert.Record;
                return upsert.LeftAsStored ? null : upsert.Record;
            }
            catch (RecreationBlockedException)
            {
                return null;
            }
        }, ct);

        if (leftAsStored is not null)
            return new(UploadedProfileSwitchOutcome.Unchanged, leftAsStored);

        return written is null
            ? new(UploadedProfileSwitchOutcome.DeletedByOwner)
            : new(created ? UploadedProfileSwitchOutcome.Created : UploadedProfileSwitchOutcome.Updated, written);
    }

    /// <summary>
    /// Deletes the switch <paramref name="dataSource"/> uploaded under <paramref name="syncIdentifier"/>,
    /// and settles again the neighbours it ended. As for any record deleted through the API, the key is
    /// not uploaded again.
    /// </summary>
    public async Task<UploadedProfileSwitchOutcome> DeleteAsync(string dataSource, string syncIdentifier, CancellationToken ct)
    {
        var stored = await _activations.FindBySyncIdentifierAsync(dataSource, syncIdentifier, ct);
        if (stored is null)
            return UploadedProfileSwitchOutcome.NotFound;
        if (!IsUploaded(stored))
            return UploadedProfileSwitchOutcome.OwnedByAnother;

        await _activations.DeleteAsync(stored.Id, WriteOrigin.Live, ct);
        await _writer.ResettleAfterRemovalAsync([stored.Id], ct);
        return UploadedProfileSwitchOutcome.Deleted;
    }

    /// <summary>
    /// The uploader-origin activation <paramref name="request"/> describes, with its record header, keeping
    /// the device link of the switch it replaces, <paramref name="stored"/>.
    /// </summary>
    internal static ProfileActivation MapToModel(UpsertProfileActivationRequest request, ProfileActivation? stored) =>
        new()
        {
            Phase = request.Phase,
            Origin = ProfileActivationOrigin.Uploader,
            SyncIdentifier = request.SyncIdentifier,
            BaseProfileName = request.BaseProfileName,
            Percentage = request.Percentage,
            TimeshiftMs = request.TimeshiftHours * 3_600_000L,
            RequestedDurationMs = request.DurationMinutes is > 0 and var minutes ? minutes * 60_000L : null,
            EnteredBy = request.EnteredBy,
            DeviceId = stored?.DeviceId,
            AdditionalProperties = string.IsNullOrWhiteSpace(request.Notes)
                ? null
                : new Dictionary<string, object?> { [ProfileActivation.NotesKey] = request.Notes },
            Timestamp = request.Timestamp.UtcDateTime,
            UtcOffset = request.UtcOffset,
            Device = request.Device,
            App = request.App,
            DataSource = request.DataSource,
        };

    /// <summary>Whether <paramref name="activation"/> is a switch sent here, rather than a treatment's or a connector's.</summary>
    private static bool IsUploaded(ProfileActivation activation) =>
        activation is { Origin: ProfileActivationOrigin.Uploader, LegacyId: null };

    /// <summary>Whether <paramref name="stored"/> already holds everything <paramref name="sent"/> writes.</summary>
    private static bool Same(ProfileActivation stored, ProfileActivation sent) =>
        stored.StartTimestamp == RecordTime.AtMillisecond(sent.StartTimestamp)
        && stored.Phase == sent.Phase
        && stored.BaseProfileName == sent.BaseProfileName
        && stored.Percentage == sent.Percentage
        && stored.TimeshiftMs == sent.TimeshiftMs
        && stored.RequestedDurationMs == sent.RequestedDurationMs
        && stored.EnteredBy == sent.EnteredBy
        && stored.UtcOffset == sent.UtcOffset
        && stored.Device == sent.Device
        && stored.App == sent.App
        && (stored.PatientDeviceId ?? PatientDeviceIds.None) == (sent.PatientDeviceId ?? PatientDeviceIds.None)
        && Notes(stored) == Notes(sent);

    private static string? Notes(ProfileActivation activation) =>
        activation.AdditionalProperties?.GetValueOrDefault(ProfileActivation.NotesKey)?.ToString();
}
