using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// Sends a treatment of any type flagged as an announcement to alarm clients as Nightscout's <c>announcement</c>, once,
/// when a <see cref="WriteOrigin.Live"/> write first stores it and it is recent. An edit, a restore, or a copy of a
/// record already stored sends nothing. One record of a treatment holds the flag
/// (<see cref="UploadedRest.LeaveAnnouncementToAnother"/>), so the treatment is sent when that one is stored.
/// </summary>
/// <remarks>
/// NIGHTSCOUT-COMPAT: Nightscout's <c>treatmentnotify</c> plugin sends the announcements of the last ten
/// minutes, and none a loop entered itself. It lets a BG check or a dose a loop entered through; here one rule holds for
/// every type. It checks again on every data load, so one stamped slightly ahead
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
            if (change.Origin != WriteOrigin.Live || change.Reannounced)
                continue;

            var now = time.GetUtcNow().UtcDateTime;
            var announcements = change.Created
                .Where(record => IsNew(record, change) && IsRecent(record, now))
                .Select(record => (Record: record, Treatment: LegacyTreatmentTables.ProjectAlone(record)))
                .Where(created => created.Treatment is { IsAnnouncement: true } treatment && !EnteredByLoop(treatment))
                .OrderBy(created => created.Treatment!.Mills);
            foreach (var (record, treatment) in announcements)
                await broadcast.BroadcastTreatmentAnnouncementAsync(ToNotify(record, treatment!));
        }
    }

    private static bool IsNew(object record, RecordTypeChange change)
    {
        var (row, legacyId) = record switch
        {
            StateSpan span => (Guid.TryParse(span.Id, out var id) ? id : (Guid?)null, span.OriginalId),
            IV4Record v4 => (v4.Id, v4.LegacyId),
            _ => (null, null),
        };
        return row is { } stored && !change.Joined.Contains(stored) && !change.Hidden.Contains(stored)
            && !StoredTreatmentsScope.Holds(legacyId);
    }

    private static bool IsRecent(object record, DateTime now) =>
        (record is StateSpan span ? span.StartTimestamp : ((IV4Record)record).Timestamp) is var at
        && at > now - Recent && at <= DeviceClockSkew.LatestCredible(now);

    private static bool EnteredByLoop(Treatment treatment) =>
        treatment.EnteredBy is { } enteredBy
        && LoopEnteredBy.Any(scheme => enteredBy.StartsWith(scheme, StringComparison.Ordinal));

    private static NotificationBase ToNotify(object record, Treatment treatment) => new()
    {
        Level = 0,
        Title = record is Note { EventType: null or "" } || string.IsNullOrEmpty(treatment.EventType)
            ? TreatmentTypes.Announcement
            : treatment.EventType,
        Message = string.IsNullOrEmpty(treatment.Notes) ? "." : treatment.Notes,
        Group = Group,
        Plugin = "treatmentnotify",
        IsAnnouncement = true,
        Timestamp = treatment.Mills,
    };
}
