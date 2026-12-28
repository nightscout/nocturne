using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Sends a treatment of any type flagged as an announcement to alarm clients as Nightscout's <c>announcement</c>, once,
/// when a <see cref="WriteOrigin.Live"/> write first stores it and it is recent. An edit, a restore, or a copy of a
/// record already stored sends nothing. An upload is sent as it came (<see cref="UploadedAnnouncements"/>), and a record
/// written on its own by the flag it holds.
/// </summary>
/// <remarks>
/// A copy of another Nocturne writes the records of a treatment on their own, under ids of their own. When text is added
/// there to a flagged dose, the flag moves to a new Note of the same group, time and type. So a treatment sent without
/// text is remembered for as long as a record of it can still be recent. A group can hold flagged notes that are
/// treatments of their own, and those are sent. The memory is of one process: after a restart in those minutes the added
/// text is sent.
/// <para>
/// NIGHTSCOUT-COMPAT: Nightscout's <c>treatmentnotify</c> plugin sends the announcements of the last ten
/// minutes, and none a loop entered itself. It lets a BG check or a dose a loop entered through; here one rule holds for
/// every type. It checks again on every data load, so one stamped slightly ahead
/// is sent once its time comes; here a write is seen once, so one within <see cref="DeviceClockSkew"/> is sent
/// at once. Nightscout also sends one that carries a glucose value out of range as an alarm; here it stays an
/// announcement, since the alert rules raise the alarm for a low or a high.
/// </para>
/// </remarks>
internal sealed class AnnouncementRecordChangeSubscriber(ISignalRBroadcastService broadcast, ITenantCache cache, TimeProvider time)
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
                .Where(record => IsNew(record, change))
                .Select(record => AnnouncementOf(record, now))
                .OfType<Announcement>()
                .Where(announcement => IsRecent(announcement.Mills, now) && !EnteredByLoop(announcement))
                .OrderBy(announcement => announcement.Mills);
            foreach (var announcement in announcements)
            {
                if (!IsTextOfOneSent(announcement))
                    await broadcast.BroadcastTreatmentAnnouncementAsync(ToNotify(announcement));
            }
        }
    }

    private sealed record Announcement(string? EventType, string? Text, string? EnteredBy, long Mills, Guid? CopiedGroup = null);

    private bool IsTextOfOneSent(Announcement announcement)
    {
        if (announcement.CopiedGroup is not { } group)
            return false;

        var key = $"announced-without-text:{group}:{announcement.Mills}:{announcement.EventType}";
        if (!string.IsNullOrEmpty(announcement.Text))
            return cache.TryGetLocal<bool>(key, out _);

        cache.SetLocal(key, true, Recent + DeviceClockSkew.Tolerance);
        return false;
    }

    private static Announcement? AnnouncementOf(object record, DateTime now)
    {
        if (UploadedAnnouncements.Current is { } uploads)
        {
            var keys = KeysOf(record);
            return uploads.Take(keys.LegacyId, keys.CorrelationId) is { } sent
                ? new(sent.EventType, sent.NotesBeforeSplit ?? sent.Notes, sent.EnteredBy, sent.MillsBeforeSplit ?? sent.Mills)
                : null;
        }

        // Read first: a write can hold a record for each reading of years.
        if (!IsRecent(record is StateSpan span ? span.StartMills : ((IV4Record)record).Mills, now)
            || LegacyTreatmentTables.ProjectAlone(record) is not { IsAnnouncement: true } treatment)
            return null;
        return new(record is Note note ? note.EventType : treatment.EventType, treatment.Notes, treatment.EnteredBy, treatment.Mills,
            record is IV4Record { DataSource: DataSources.NocturneRemoteConnector } copy ? copy.CorrelationId : null);
    }

    private static (Guid? Row, string? LegacyId, Guid? CorrelationId) KeysOf(object record) => record switch
    {
        StateSpan span => (span.RecordId, span.OriginalId, null),
        IV4Record v4 => (v4.Id, v4.LegacyId, v4.CorrelationId),
        _ => default,
    };

    private static bool IsNew(object record, RecordTypeChange change) =>
        KeysOf(record).Row is { } row && !change.Joined.Contains(row) && !change.Hidden.Contains(row);

    private static bool IsRecent(long mills, DateTime now) =>
        mills.ToUtcDateTime() is var at && at > now - Recent && at <= DeviceClockSkew.LatestCredible(now);

    private static bool EnteredByLoop(Announcement announcement) =>
        announcement.EnteredBy is { } enteredBy
        && LoopEnteredBy.Any(scheme => enteredBy.StartsWith(scheme, StringComparison.Ordinal));

    private static NotificationBase ToNotify(Announcement announcement) => new()
    {
        Level = 0,
        Title = string.IsNullOrEmpty(announcement.EventType) ? TreatmentTypes.Announcement : announcement.EventType,
        Message = string.IsNullOrEmpty(announcement.Text) ? "." : announcement.Text,
        Group = Group,
        Plugin = "treatmentnotify",
        IsAnnouncement = true,
        Timestamp = announcement.Mills,
    };
}
