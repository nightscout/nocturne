using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// Sends an announcement note to alarm clients as Nightscout's <c>announcement</c>, once, when a
/// <see cref="WriteOrigin.Live"/> write first stores it and it is recent. An edit, a restore, or a copy of a
/// note already stored sends nothing.
/// </summary>
/// <remarks>
/// NIGHTSCOUT-COMPAT: Nightscout's <c>treatmentnotify</c> plugin sends the announcements of the last ten
/// minutes, and none a loop entered itself. It checks again on every data load, so one stamped slightly ahead
/// is sent once its time comes; here a write is seen once, so one within <see cref="DeviceClockSkew"/> is sent
/// at once. Nightscout also sends one that carries a glucose value out of range as an alarm; here it stays an
/// announcement, since the alert rules raise the alarm for a low or a high.
/// </remarks>
internal sealed class AnnouncementRecordChangeSubscriber(ISignalRBroadcastService broadcast, TimeProvider time)
    : IRecordChangeSubscriber
{
    internal static readonly TimeSpan Recent = TimeSpan.FromMinutes(10);

    private const string Group = "Announcement";

    private static readonly string[] LoopEnteredBy = ["openaps://", "loop://"];

    public RecordChangeStage Stage => RecordChangeStage.Announce;

    public async Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        foreach (var change in batch.Changes)
        {
            if (change.Origin != WriteOrigin.Live || change.Reannounced || change.RecordType != typeof(Note))
                continue;

            var now = time.GetUtcNow().UtcDateTime;
            foreach (var note in change.Created.Cast<Note>()
                         .Where(note => note.IsAnnouncement
                             && !change.Joined.Contains(note.Id)
                             && !change.Hidden.Contains(note.Id)
                             && note.Timestamp > now - Recent
                             && note.Timestamp <= DeviceClockSkew.LatestCredible(now)
                             && !EnteredByLoop(note))
                         .OrderBy(note => note.Timestamp))
                await broadcast.BroadcastTreatmentAnnouncementAsync(ToNotify(note));
        }
    }

    private static bool EnteredByLoop(Note note) =>
        KeptField.String(note.AdditionalProperties, UploadedAppFields.EnteredByKey) is { } enteredBy
        && LoopEnteredBy.Any(scheme => enteredBy.StartsWith(scheme, StringComparison.Ordinal));

    private static NotificationBase ToNotify(Note note) => new()
    {
        Level = 0,
        Title = string.IsNullOrEmpty(note.EventType) ? TreatmentTypes.Announcement : note.EventType,
        Message = string.IsNullOrEmpty(note.Text) ? "." : note.Text,
        Group = Group,
        Plugin = "treatmentnotify",
        IsAnnouncement = true,
        Timestamp = note.Mills,
    };
}
