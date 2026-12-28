using System.Text.Json;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Uploads;

/// <summary>
/// The texts of an uploaded record that are longer than their column and must not be cut: an identity, which cut
/// could make two records one, and a text that something looks up or reads whole, such as a profile name or a unit.
/// A record that holds one is refused alone, before the write, since PostgreSQL would refuse every record beside it.
/// So is one whose time no date can hold (<see cref="RepresentableInstant"/>), unless it is a treatment, a status or
/// a profile that deletes the record its id names, which needs no time.
/// </summary>
/// <remarks>
/// The texts of a treatment are not here: its write tells which record of a batch the store refused
/// (<see cref="Treatments.TreatmentRefusal"/>).
/// </remarks>
internal static class UnstorableText
{
    /// <returns>Why <paramref name="entry"/> cannot be stored, fit to show the client, or null.</returns>
    public static string? ReasonFor(Entry entry) =>
        RepresentableInstant.RefusalOf(entry.Mills)
        ?? TooLong("_id", entry.Id, RecordColumnLengths.LegacyId)
        ?? TooLong("data_source", entry.DataSource, RecordColumnLengths.Provenance);

    /// <inheritdoc cref="ReasonFor(Entry)"/>
    /// <remarks>Only for a status that stores a snapshot or a span under its id.</remarks>
    public static string? ReasonFor(DeviceStatus status) =>
        TooLong("_id", status.Id, RecordColumnLengths.LegacyId);

    /// <summary>Why the time <paramref name="status"/> is dated by refuses it, or null.</summary>
    public static string? TimeReasonFor(DeviceStatus status) =>
        status.IsValid == false ? null : RepresentableInstant.RefusalOf(status.Mills != 0 ? status.Mills : status.Date ?? 0);

    /// <inheritdoc cref="TimeReasonFor(DeviceStatus)"/>
    public static string? TimeReasonFor(Treatment treatment) =>
        treatment.IsValid == false ? null : RepresentableInstant.RefusalOf(treatment.Mills);

    /// <summary>
    /// Why the time <paramref name="profile"/> starts at (<see cref="ProfileDecomposer.VersionStart"/>), or without one
    /// its v3 <c>date</c>, refuses it, or null.
    /// </summary>
    private static string? TimeReasonFor(Profile profile) =>
        profile.IsValid == false || UploaderTimestamp.TryParse(profile.StartDate, out _) ? null
        : profile.Mills != 0 ? RepresentableInstant.RefusalOf(profile.Mills)
        : UploaderTimestamp.TryParse(profile.CreatedAt, out _) ? null
        : RepresentableInstant.RefusalOf(profile.Date ?? 0);

    /// <inheritdoc cref="ReasonFor(Entry)"/>
    /// <remarks>
    /// A heart rate or step count keeps no id but an ObjectId, and a state span cuts its source, so each is asked
    /// only for what its table holds.
    /// </remarks>
    public static string? ReasonFor(Activity activity) =>
        RepresentableInstant.RefusalOf(activity.Mills != 0 ? activity.Mills : ActivityTime.MillsOf(activity))
        ?? TextReasonFor(activity);

    private static string? TextReasonFor(Activity activity) => ActivityRouting.Classify(activity) switch
    {
        ActivityDestination.HeartRate or ActivityDestination.StepCount =>
            TooLong("data_source", activity.DataSource, RecordColumnLengths.Provenance),
        ActivityDestination.SleepSession =>
            TooLong("_id", activity.Id, ColumnLengths.SleepSession.OriginalId)
            ?? TooLong("data_source", activity.DataSource, RecordColumnLengths.Provenance),
        _ => TooLong("_id", activity.Id, ColumnLengths.StateSpan.LegacyId),
    };

    /// <inheritdoc cref="ReasonFor(Entry)"/>
    public static string? ReasonFor(Profile profile) => !ProfileDecomposer.CarriesWritableStore(profile)
        ? null
        : TimeReasonFor(profile)
        ?? TooLong("startDate", RecordTime.FitUploaded(profile.StartDate, ColumnLengths.TherapySettings.StartDate), ColumnLengths.TherapySettings.StartDate)
        ?? profile.Store
            .Where(store => !ProfileDecomposer.IsProfileSwitchStoreName(store.Key))
            .Select(store =>
                TooLong("profile name", store.Key, RecordColumnLengths.ScheduleProfileName)
                ?? TooLong("_id with the profile name", LegacyIdCase.DocumentKey(profile.Id ?? "", store.Key), RecordColumnLengths.LegacyId)
                ?? TooLong("timezone", store.Value.Timezone, ColumnLengths.TherapySettings.Timezone)
                ?? TooLong("units", store.Value.Units ?? profile.Units, ColumnLengths.TherapySettings.Units))
            .FirstOrDefault(reason => reason is not null);

    /// <inheritdoc cref="ReasonFor(Entry)"/>
    public static string? ReasonFor(Food food) =>
        TooLong("data_source", food.DataSource, ColumnLengths.Food.ExternalSource);

    /// <inheritdoc cref="ReasonFor(Entry)"/>
    public static string? ReasonFor(Settings settings) =>
        TooLong("key", settings.Key, ColumnLengths.Settings.Key)
        ?? TooLong("created_at", settings.CreatedAt, ColumnLengths.Settings.CreatedAt);

    /// <inheritdoc cref="ReasonFor(Entry)"/>
    public static string? ReasonFor(ConnectorFoodEntryImport import) =>
        TooLong("id of the entry", import.ExternalEntryId?.Trim(), ColumnLengths.ConnectorFoodEntry.ExternalEntryId)
        ?? TooLong("id of the food", import.ExternalFoodId?.Trim(), ColumnLengths.ConnectorFoodEntry.ExternalFoodId)
        ?? TooLong("id of the food", import.Food?.ExternalId?.Trim(), ColumnLengths.Food.ExternalId);

    /// <inheritdoc cref="ReasonFor(Entry)"/>
    public static string? ReasonFor(SystemEvent systemEvent) =>
        TooLong("id", systemEvent.OriginalId, ColumnLengths.SystemEvent.OriginalId);

    /// <inheritdoc cref="ReasonFor(Entry)"/>
    /// <remarks>For a record a connector builds itself, which passes no validator.</remarks>
    public static string? ReasonFor(IV4Record record) =>
        TooLong("id", record.LegacyId, RecordColumnLengths.LegacyId)
        ?? ReasonForKey(record.DataSource, (record as ISyncIdentified)?.SyncIdentifier)
        ?? TooLong("pump_record_id", record switch
        {
            Bolus bolus => bolus.PumpRecordId,
            TempBasal tempBasal => tempBasal.PumpRecordId,
            _ => null,
        }, RecordColumnLengths.PumpRecordId);

    /// <inheritdoc cref="ReasonFor(Entry)"/>
    /// <remarks>For the sync key of a health sample, which is all of it that is not cut.</remarks>
    public static string? ReasonForKey(string? dataSource, string? syncIdentifier) =>
        TooLong("data_source", dataSource, RecordColumnLengths.Provenance)
        ?? TooLong("sync_identifier", syncIdentifier, RecordColumnLengths.SyncIdentifier);

    /// <summary>The records of an upload that can be written, and the refused ones by their position in it.</summary>
    public static (List<T> Storable, IReadOnlyList<BulkWriteRejection<T>> Refused) Split<T>(
        IReadOnlyList<T> records, Func<T, string?> reasonFor)
    {
        var storable = new List<T>(records.Count);
        var refused = new List<BulkWriteRejection<T>>();
        for (var i = 0; i < records.Count; i++)
        {
            if (reasonFor(records[i]) is { } reason)
                refused.Add(new BulkWriteRejection<T>(i, records[i], reason));
            else
                storable.Add(records[i]);
        }

        return (storable, refused);
    }

    /// <summary>
    /// <paramref name="refused"/>, in ascending position, with what the write of the other records refused:
    /// <paramref name="later"/>, whose positions count those records alone, moved to their position in the upload.
    /// </summary>
    public static IReadOnlyList<BulkWriteRejection<T>> WithLater<T>(
        this IReadOnlyList<BulkWriteRejection<T>> refused, IReadOnlyList<BulkWriteRejection<T>> later) =>
    [
        .. refused.Concat(later.Select(r => r with { Index = refused.Aggregate(r.Index, (at, before) => before.Index <= at ? at + 1 : at) }))
            .OrderBy(r => r.Index),
    ];

    /// <summary>
    /// Refuses an edit, which holds one record, when <paramref name="reasonFor"/> gives a reason, and keeps the cause
    /// as a create's refusal is kept.
    /// </summary>
    /// <exception cref="InputRefusedException">The record cannot be stored.</exception>
    public static async Task RefuseEditAsync<T>(
        T record, Func<T, string?> reasonFor, Func<BulkWriteRejection<T>, RefusedUpload> causeOf, IRejectedUploadRecorder? recorder)
    {
        if (reasonFor(record) is not { } reason)
            return;

        await RecordAsync([new BulkWriteRejection<T>(0, record, reason)], causeOf, recorder);
        throw new InputRefusedException(reason);
    }

    /// <summary>Keeps the causes of <paramref name="refused"/> in the rejected uploads.</summary>
    public static Task RecordAsync<T>(
        IReadOnlyList<BulkWriteRejection<T>> refused, Func<BulkWriteRejection<T>, RefusedUpload> causeOf, IRejectedUploadRecorder? recorder) =>
        refused.Count == 0 || recorder is null
            ? Task.CompletedTask
            : recorder.RecordAsync([.. refused.Select(causeOf)], CancellationToken.None);

    public static RefusedUpload Of(BulkWriteRejection<Entry> refused) =>
        new("entry", refused.Reason, refused.Record.DataSource, refused.Record.App, refused.Record.Device);

    /// <summary>The cause of a refused record that a connector built itself.</summary>
    public static RefusedUpload Of<TRecord>(BulkWriteRejection<TRecord> refused, string source)
    {
        var record = refused.Record as IV4Record;
        return new(NameOf(typeof(TRecord)), refused.Reason, source, record?.App, record?.Device);
    }

    /// <summary>The type as the owner reads it: a sensor reading is the entry an uploader sends, any other its own words.</summary>
    private static string NameOf(Type record) => record == typeof(SensorGlucose)
        ? "entry"
        : JsonNamingPolicy.KebabCaseLower.ConvertName(record.Name).Replace('-', ' ');

    public static RefusedUpload Of(BulkWriteRejection<DeviceStatus> refused, string? source) =>
        new("device status", refused.Reason, source, null, refused.Record.Device);

    public static RefusedUpload Of(BulkWriteRejection<Activity> refused) =>
        new("activity", refused.Reason, refused.Record.DataSource, refused.Record.EnteredBy, null);

    public static RefusedUpload Of(BulkWriteRejection<Profile> refused) =>
        new("profile", refused.Reason, refused.Record.DataSource, refused.Record.EnteredBy, null, refused.Record.Id is { Length: > 0 } id ? id : refused.Record.StartDate);

    public static RefusedUpload Of(BulkWriteRejection<Food> refused) =>
        new("food", refused.Reason, refused.Record.DataSource, null, null);

    public static RefusedUpload Of(BulkWriteRejection<ConnectorFoodEntryImport> refused) =>
        new("food entry", refused.Reason, refused.Record.ConnectorSource, null, null);

    private static string? TooLong(string field, string? text, int length) =>
        text?.Length > length ? $"The {field} is longer than Nocturne can store ({length} characters)" : null;
}
