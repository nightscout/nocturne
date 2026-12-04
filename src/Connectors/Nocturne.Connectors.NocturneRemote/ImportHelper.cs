using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.NocturneRemote;

/// <summary>
///     Prepares V4 records for import: the source Id becomes the LegacyId and the Id is cleared, so
///     the publish stamps a local one.
/// </summary>
/// <remarks>
///     Every other id a record carries names a row of the remote instance, which the local database
///     does not hold, so each is cleared rather than written into a foreign key it would violate. A
///     record without a patient device is attributed to a local one at ingest. A bolus loses its link
///     to the calculation and the APS snapshot behind it: both arrive under new local ids.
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

            switch (record)
            {
                case Bolus bolus:
                    bolus.DeviceId = null;
                    bolus.BolusCalculationId = null;
                    bolus.ApsSnapshotId = null;
                    break;
                case DeviceEvent deviceEvent:
                    deviceEvent.DeviceId = null;
                    break;
            }
        }

        return list;
    }
}
