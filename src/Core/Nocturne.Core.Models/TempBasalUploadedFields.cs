using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Carries the fields an uploader sends on a temp basal into the V4 record, so the projected treatment
/// returns them as uploaded: those of <see cref="UploadedAppFields"/>, <see cref="UploadedPumpFields"/> and
/// <see cref="UploadedSyncIdentifier"/>, and <c>duration</c> from AAPS, <c>enteredBy</c>, and the <c>reason</c>
/// Loop sends on a suspend.
/// </summary>
/// <remarks>
/// The uploader fields are kept apart from <see cref="V4RecordBase.Device"/> by
/// <see cref="UploadedAppFields.KeepUploader"/>. A V4 client's row keeps none and serves the app it
/// names itself by (<see cref="V4ClientApp"/>).
/// </remarks>
public static class TempBasalUploadedFields
{
    private const string ReasonKey = "reason";
    private const string SuspendReason = "suspend";

    public static Dictionary<string, object?>? Keep(Dictionary<string, object?>? record, Treatment treatment)
    {
        record = UploadedPumpFields.Keep(record, treatment);
        record = UploadedAppFields.KeepAll(record, treatment);
        record = UploadedSyncIdentifier.Keep(record, treatment);
        record = KeptField.Add(record, ReasonKey, treatment.Reason);
        return KeptField.Add(
            record,
            StateSpanMetadataExtensions.UploadedDurationKey,
            StateSpanMetadataExtensions.UploadedDurationOf(treatment));
    }

    public static void Restore(Treatment treatment, TempBasal tempBasal)
    {
        treatment.Reason = KeptField.String(tempBasal.AdditionalProperties, ReasonKey);
        UploadedPumpFields.Restore(treatment, tempBasal.AdditionalProperties, tempBasal.PumpRecordId);
        UploadedSyncIdentifier.Restore(treatment, tempBasal.AdditionalProperties, tempBasal.SyncIdentifier);
        UploadedAppFields.RestoreAll(
            treatment, tempBasal.AdditionalProperties, tempBasal.App, V4ClientApp(tempBasal), tempBasal.Device);
    }

    /// <summary>The app a V4 client named itself by, on a row it wrote; the decomposer keeps a legacy id on every row it writes.</summary>
    private static string? V4ClientApp(TempBasal tempBasal) =>
        tempBasal.LegacyId is null ? tempBasal.App : null;

    /// <summary>
    /// The <c>enteredBy</c> a V4 client's row, or an edit echoing one, carries: the one the row kept, else its
    /// app. Read off the stored row, whose legacy id the store sets before the edit is decomposed, so
    /// <see cref="V4ClientApp"/> no longer marks it. A row of another uploader that kept none gives its app
    /// too, which its reads do not serve.
    /// </summary>
    public static string? ServedEnteredBy(TempBasal stored) =>
        KeptField.String(stored.AdditionalProperties, UploadedAppFields.EnteredByKey) ?? stored.App;

    /// <summary>Whether <paramref name="reason"/> is the one a suspension is uploaded with.</summary>
    public static bool IsSuspendReason(string? reason) =>
        string.Equals(reason, SuspendReason, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="stored"/> kept a suspend reason, so a body carrying it again is a re-send or an
    /// echo of a read rather than a first statement.
    /// </summary>
    public static bool KeptSuspendReason(TempBasal stored) =>
        IsSuspendReason(KeptField.String(stored.AdditionalProperties, ReasonKey));

    /// <summary>
    /// A copy of the kept fields of an edit that states <paramref name="origin"/>, with those that contradict it
    /// dropped: a <c>suspend</c> reason under any other origin, and an <c>automatic</c> flag the origin does not give.
    /// </summary>
    public static Dictionary<string, object?>? Restate(
        IReadOnlyDictionary<string, object?>? kept, TempBasalOrigin origin)
    {
        var record = TempBasalAutomaticFlag.Restate(kept, origin);
        if (origin != TempBasalOrigin.Suspended && IsSuspendReason(KeptField.String(record, ReasonKey)))
            record!.Remove(ReasonKey);

        return record;
    }

    /// <summary>
    /// Takes the duration of <paramref name="tempBasal"/> as Nocturne's own, as <see cref="Treatment.DisownDuration"/>
    /// does for a treatment: a connector's copy of another server's record serves whole, not with the
    /// fraction its uploader sent.
    /// </summary>
    public static void DisownDuration(TempBasal tempBasal) =>
        tempBasal.AdditionalProperties?.Remove(StateSpanMetadataExtensions.UploadedDurationKey);

    /// <summary>The <c>duration</c> in minutes the uploader sent, when the record kept it.</summary>
    public static double? UploadedDuration(IReadOnlyDictionary<string, object?>? record) =>
        KeptField.Double(record, StateSpanMetadataExtensions.UploadedDurationKey);
}
