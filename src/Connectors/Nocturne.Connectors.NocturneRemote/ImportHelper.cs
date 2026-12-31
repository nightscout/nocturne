using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.V4;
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
///     key it would violate. The patient device and the patient insulin are the exception: a tenant that
///     mirrors the remote's (<see cref="PatientLinks"/>) refers to its own copy of them. A record without a
///     patient device is attributed to a local one at ingest. A bolus loses its link to the calculation and the APS snapshot behind it, and a temp
///     basal its APS snapshot: a local snapshot carries the devicestatus id, not the remote's. The
///     insulin context of a bolus, basal injection or temp basal keeps the name, DIA, peak and curve
///     it was given, and has an empty patient insulin id where no copy is mirrored. The publisher resolves that id for a bolus and
///     a basal injection, to the local patient insulin of that name or formulation, or creates one,
///     and a context whose curve is its formulation's catalogue default takes the curve of that
///     insulin when it holds one the person set. A temp basal keeps the empty id.
///     <para>
///     A temp basal whose origin the remote holds as a default, not yet judged or with no snapshot near
///     enough to judge it by, comes with <see cref="TempBasalOriginEvidence.Uploader"/>, so this instance
///     judges it against the snapshots it has. One that the remote links to a snapshot is settled by that
///     link, which is not imported, so it comes as the loop's.
///     </para>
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
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<NocturneRemoteConnectorConfiguration>();

    /// <summary>
    ///     Prepares a collection of V4 records for import into the local instance.
    /// </summary>
    /// <param name="records">The records, as the remote serves them.</param>
    /// <param name="links">The copies of the remote's patient devices and insulins the records refer to.</param>
    public static List<T> PrepareForImport<T>(IEnumerable<T> records, PatientLinks links) where T : IV4Record
    {
        var list = records.ToList();
        foreach (var record in list)
        {
            // These two read the remote's legacy id, so they come before that is replaced.
            if (record is TempBasal judged)
                (judged.Origin, judged.OriginEvidence) = TempBasalOriginProvenance.EvidenceOf(judged) switch
                {
                    TempBasalOriginEvidence.Uploader or TempBasalOriginEvidence.Uncorroborated => judged.ApsSnapshotId is null
                        ? (judged.Origin, TempBasalOriginEvidence.Uploader)
                        : (TempBasalOrigin.Algorithm, TempBasalOriginEvidence.Snapshot),
                    var evidence => (judged.Origin, evidence),
                };

            if (record is BolusCalculation { LegacyId.Length: > 0 } calculation && !IsOfAClient(calculation))
                SettleRecommendation(calculation);

            record.LegacyId = record.Id.ToString();
            record.Id = Guid.Empty;

            if (record is IPatientDeviceLinked linked)
                linked.PatientDeviceId = linked.PatientDeviceId is { } device ? links.Devices.HeldCopyOf(device) : null;

            if (record is IInsulinContextHolder { InsulinContext: { } insulin } holder)
                holder.InsulinContext = insulin with
                {
                    PatientInsulinId = insulin.PatientInsulinId == Guid.Empty
                        ? Guid.Empty
                        : links.Insulins.CopyOf(insulin.PatientInsulinId) ?? Guid.Empty,
                };

            // The copies are rows of the remote. This instance links the ones it holds itself.
            if (record is IStandsForCopies standing)
                (standing.HiddenCopies, standing.ShownAsId) = (null, null);

            switch (record)
            {
                case Bolus bolus:
                    bolus.DeviceId = null;
                    bolus.BolusCalculationId = null;
                    bolus.ApsSnapshotId = null;
                    BolusUploadedFields.DisownDuration(bolus);
                    break;
                case TempBasal tempBasal:
                    tempBasal.DeviceId = null;
                    tempBasal.ApsSnapshotId = null;
                    TempBasalUploadedFields.DisownDuration(tempBasal);
                    break;
                // AAPS expects whole minutes on imports. Notes and carbs have no end time to derive them from.
                case CarbIntake { AdditionalProperties: { } fields }
                    when KeptField.Double(fields, StateSpanMetadataExtensions.UploadedDurationKey) is { } minutes:
                    fields[StateSpanMetadataExtensions.UploadedDurationKey] = Math.Round(minutes);
                    break;
                case Note { AdditionalProperties: { } fields }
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
    ///     Whether a client wrote the calculation over v4, and so gave its whole recommendation: it has a legacy id only
    ///     after an edit over v1 or a pull of its own upstream copy, which name it by its row. A record of the Nightscout
    ///     connector, of an import or of this connector can be under the id of another instance's row, and is an upload or
    ///     a copy.
    /// </summary>
    private static bool IsOfAClient(BolusCalculation calculation) =>
        calculation.DataSource is not (DataSources.NightscoutConnector or DataSources.NightscoutApiImport or DataSources.MongoDbImport
            or DataSources.NocturneRemoteConnector)
        && MongoObjectId.IsStoredRowId(calculation.LegacyId);

    /// <summary>
    ///     Reads the recommendation of a record that was uploaded to the remote or synced by it, as the
    ///     <c>StoreTheWholeRecommendation</c> migration converts a stored one. A remote does not say which release it
    ///     runs, so a whole that a client later put on such a record without its parts is read as an earlier release
    ///     stored it.
    /// </summary>
    private static void SettleRecommendation(BolusCalculation calculation)
    {
        if (calculation is { InsulinRecommendationForCorrection: null, InsulinRecommendation: { } stored })
            switch (calculation.DataSource)
            {
                case DataSources.MyLifeConnector:
                    calculation.InsulinRecommendationForCarbs ??= stored;
                    break;
                case DataSources.TConnectSyncConnector or DataSources.NocturneRemoteConnector:
                    break;
                default:
                    calculation.InsulinRecommendationForCorrection = stored;
                    break;
            }

        calculation.InsulinRecommendation = BolusCalculation.WholeRecommendation(
            calculation.InsulinRecommendationForCarbs, calculation.InsulinRecommendationForCorrection);
    }

    /// <summary>
    ///     Keys each remote state span under this connector's prefix and the id the remote names it by: its
    ///     original id, or else its row id. The store holds one live span per original id whatever its source,
    ///     so a span the remote stored under the key a local connector also writes would otherwise share that
    ///     connector's row. A Profile span keeps its id, which the profile activation it is published as is
    ///     keyed by.
    /// </summary>
    public static List<StateSpan> PrepareStateSpansForImport(IEnumerable<StateSpan> spans)
    {
        var list = spans.ToList();
        foreach (var span in list.Where(span => span.Category != StateSpanCategory.Profile))
        {
            span.OriginalId = KeyOf(span) ?? span.OriginalId;
            span.Id = null;
        }

        return list;
    }

    /// <summary>
    ///     Keys each remote activity stored as a state span (<see cref="ActivityDestination.StateSpan"/>) as
    ///     <see cref="PrepareStateSpansForImport"/> keys the span it was projected from: the remote serves an
    ///     Exercise, Illness, Travel or Motion span on its state-span list and again as an activity named by the
    ///     same id, so one remote span reached by both crawls is one row. Heart rates, step counts and sleep
    ///     sessions keep the remote's id.
    /// </summary>
    public static List<Activity> PrepareActivitiesForImport(IEnumerable<Activity> activities)
    {
        var list = activities.ToList();
        foreach (var activity in list)
        {
            if (activity.Id is { Length: > 0 } id && ActivityRouting.Classify(activity) == ActivityDestination.StateSpan)
                activity.Id = MirrorKey(id);
        }

        return list;
    }

    /// <summary>
    ///     The prefixed key of <paramref name="id"/>, or <paramref name="id"/> in its stored case when the prefixed
    ///     key would not fit <c>original_id</c>, as the <c>RekeyMirroredStateSpans</c> migration leaves such a row.
    /// </summary>
    private static string MirrorKey(string id)
    {
        var stored = LegacyIdCase.Stored(id);
        var key = LegacyIds.Of(stored);
        return key.Length <= ColumnLengths.StateSpan.LegacyId ? key : stored;
    }

    /// <summary>
    ///     Gives a copied heart rate or step count the name its source has there (<see cref="HealthSourceName"/>), which for
    ///     a copy of a copy names each instance on the way, and a sync identifier of its own per source: all copies are
    ///     stored under one data source, where two sources that use the same identifier would share a row.
    /// </summary>
    public static HeartRate PrepareSeriesForImport(HeartRate remote)
    {
        remote.OriginSource = new HealthSourceName(remote.DataSource, remote.OriginSource).ToString();
        remote.SyncIdentifier = OfSource(remote.SyncIdentifier, remote.OriginSource);
        return remote;
    }

    /// <inheritdoc cref="PrepareSeriesForImport(HeartRate)"/>
    public static StepCount PrepareSeriesForImport(StepCount remote)
    {
        remote.OriginSource = new HealthSourceName(remote.DataSource, remote.OriginSource).ToString();
        remote.SyncIdentifier = OfSource(remote.SyncIdentifier, remote.OriginSource);
        return remote;
    }

    /// <remarks>The source comes last, since the start of an identifier says that a step count can be a running total.</remarks>
    private static string? OfSource(string? identifier, string? source) =>
        string.IsNullOrEmpty(identifier) ? null
        : $"{identifier}@{source}" is { Length: <= RecordColumnLengths.SyncIdentifier } own ? own
        : null;

    /// <summary>The key <see cref="PrepareStateSpansForImport"/> stores <paramref name="remote"/> under.</summary>
    public static string? KeyOf(StateSpan remote) =>
        (remote.OriginalId ?? remote.Id) is { Length: > 0 } id ? MirrorKey(id) : null;

    /// <summary>
    ///     The remote's id in a key of <see cref="MirrorKey"/>, or null for a key without the prefix: a span this
    ///     instance opened itself from a copied record, or one whose id was too long for the prefix.
    /// </summary>
    public static string? RemoteIdOf(string key)
    {
        var lead = LegacyIds.Of(string.Empty);
        return key.StartsWith(lead, StringComparison.Ordinal) ? key[lead.Length..] : null;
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
