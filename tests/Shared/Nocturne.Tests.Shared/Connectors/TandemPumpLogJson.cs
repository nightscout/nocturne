namespace Nocturne.Tests.Shared.Connectors;

/// <summary>
///     The JSON the Tandem source answers with, as the connector tests serve it: the pumper listing
///     and the pump-log events. An event carries the assignment id and sequence group the instance was
///     made with; an event with no assignment id leaves the field out.
/// </summary>
public sealed class TandemPumpLogJson(string? assignmentId = null, int sequenceGroup = 0)
{
    public static readonly DateTime TandemEpoch = new(2008, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static string Pumper(
        string assignmentId, string maxDateOfEvents, string rangeStart, string rangeEnd,
        string modelName = "Tandem Mobi", string serialNumber = "1111111") =>
        $$$"""{"pumps": [{"assignmentId": "{{{assignmentId}}}", "serialNumber": "{{{serialNumber}}}", "modelNumber": "0", "modelName": "{{{modelName}}}", "softwareVersion": "1.0", "maxDateOfEvents": "{{{maxDateOfEvents}}}", "availableDataRange": {"start": "{{{rangeStart}}}", "end": "{{{rangeEnd}}}"}}]}""";

    public static string PumpLogs(IEnumerable<string> events, IEnumerable<string> clockChanges) =>
        $$"""{"events": [{{string.Join(",", events)}}], "clockChanges": [{{string.Join(",", clockChanges)}}]}""";

    public string Event(int code, long sequenceNumber, string pumpDateTime, string eventProperties)
    {
        var assignment = assignmentId is null ? "" : $"\"deviceAssignmentId\": \"{assignmentId}\", ";
        return $$$"""{{{{assignment}}}"eventCode": {{{code}}}, "sequenceGroup": {{{sequenceGroup}}}, "sequenceNumber": {{{sequenceNumber}}}, "pumpDateTime": "{{{pumpDateTime}}}", "eventProperties": {{{eventProperties}}}}""";
    }

    public string Basal(long sequenceNumber, string pumpDateTime) =>
        Event(279, sequenceNumber, pumpDateTime,
            """{"commandedRateSource": 3, "commandedRate": 800, "profileBasalRate": 800, "algorithmRate": 800, "tempRate": 65535}""");

    public string DailyBasal(long sequenceNumber, string pumpDateTime) =>
        Event(81, sequenceNumber, pumpDateTime,
            """{"dailyTotalBasal": 10.5, "lastBasalRate": 0.8, "iob": 1.5, "batteryChargePercentMSBRaw": 15, "batteryChargePercentLSBRaw": 0, "batteryLipoMilliVolts": 4000}""");

    public string Cgm(long sequenceNumber, string pumpDateTime, string egvDateTime, int mgdl)
    {
        var egv = (long)(DateTime.SpecifyKind(DateTime.Parse(egvDateTime), DateTimeKind.Utc) - TandemEpoch).TotalSeconds;
        return Event(399, sequenceNumber, pumpDateTime,
            $$"""{"glucoseValueStatus": 0, "cgmDataType": [0], "rate": 0, "algorithmState": 32, "rssi": -78, "currentGlucoseDisplayValue": {{mgdl}}, "egvTimeStamp": {{egv}}, "egvInfoBitmask": [0], "interval": 0}""");
    }
}
