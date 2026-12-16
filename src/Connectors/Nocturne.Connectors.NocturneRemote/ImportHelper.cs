using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.NocturneRemote;

/// <summary>
///     Prepares remote records for import. A V4 record's source Id becomes its LegacyId and the Id is
///     cleared, so the publish stamps a local one; a sleep session is keyed as the activity write keys
///     it.
/// </summary>
/// <remarks>
///     Every other id a record carries but its correlation id names a row of the remote instance,
///     which the local database does not hold, so each is cleared rather than written into a foreign
///     key it would violate. A record without a patient device is attributed to a local one at
///     ingest. A bolus loses its link to the calculation and the APS snapshot behind it, and a temp
///     basal its APS snapshot: a local snapshot carries the devicestatus id, not the remote's. The
///     insulin context of a bolus, basal injection or temp basal keeps the name, DIA, peak and curve
///     it was given, and an empty patient insulin id. The publisher resolves that id for a bolus and
///     a basal injection, to the local patient insulin of that name or formulation, or creates one,
///     and a context whose curve is its formulation's catalogue default takes the curve of that
///     insulin when it holds one the person set. A temp basal keeps the empty id.
///     <para>
///     A temp basal also loses the duration its uploader sent, so it is served whole as every
///     connector's is (<see cref="TempBasalUploadedFields.DisownDuration"/>).
///     </para>
///     <para>
///     <see cref="IV4Record.CorrelationId"/> is kept. It names no row: the records split from one
///     treatment share it, and each arrives with the same value.
///     </para>
/// </remarks>
public static class ImportHelper
{
    /// <summary>
    ///     Prepares a collection of V4 records for import into the local instance.
    /// </summary>
    public static List<T> PrepareForImport<T>(IEnumerable<T> records) where T : IV4Record
    {
        var list = records.ToList();
        foreach (var record in list)
        {
            record.LegacyId = record.Id.ToString();
            record.Id = Guid.Empty;

            if (record is IPatientDeviceLinked linked)
                linked.PatientDeviceId = null;

            if (record is IInsulinContextHolder { InsulinContext: { } insulin } holder)
                holder.InsulinContext = insulin with { PatientInsulinId = Guid.Empty };

            switch (record)
            {
                case Bolus bolus:
                    bolus.DeviceId = null;
                    bolus.BolusCalculationId = null;
                    bolus.ApsSnapshotId = null;
                    break;
                case TempBasal tempBasal:
                    tempBasal.DeviceId = null;
                    tempBasal.ApsSnapshotId = null;
                    TempBasalUploadedFields.DisownDuration(tempBasal);
                    break;
                // AAPS expects whole minutes on imports. Notes have no end time to derive them from.
                case Note { IsAnnouncement: true, AdditionalProperties: { } fields }
                    when KeptField.Double(fields, StateSpanMetadataExtensions.UploadedDurationKey) is { } minutes:
                    fields[StateSpanMetadataExtensions.UploadedDurationKey] = Math.Round(minutes);
                    break;
                case DeviceEvent deviceEvent:
                    deviceEvent.DeviceId = null;
                    break;
            }
        }

        return list;
    }

    /// <summary>
    ///     Keys remote sleep sessions as the activity write keys the same sessions
    ///     (<see cref="ActivityRouting.KeySleepSession"/>), so a session an earlier activity sync stored
    ///     is replaced in place.
    /// </summary>
    public static List<SleepSession> PrepareSleepForImport(IEnumerable<SleepSession> sessions)
    {
        var list = sessions.ToList();
        foreach (var session in list)
            ActivityRouting.KeySleepSession(session, ActivityRouting.SleepActivityId(session));

        return list;
    }
}
