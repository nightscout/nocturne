using Microsoft.Extensions.Logging;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.CareLink.Utilities;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.CareLink.Mappers;

public class CareLinkSensorGlucoseMapper(ILogger logger)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<CareLinkConnectorConfiguration>();

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>The payload's usable readings, newest first.</summary>
    /// <param name="data">The payload.</param>
    /// <param name="pumpOffsetMs">The offset the sync reads pump times with.</param>
    /// <param name="silentSince">When a silent pump last uploaded (<see cref="CareLinkPumpSilence.SilentSince"/>), or null.</param>
    /// <param name="firstSeen">What an earlier sync kept of the same upload, or null.</param>
    /// <param name="served">
    /// Takes each usable reading, unread when it is left out because the pump's clock stood still. A reading of a
    /// silent pump dated after its last upload is left out too, and not added: a fast clock dates it so.
    /// </param>
    public List<SensorGlucose> Map(
        CareLinkData data,
        double pumpOffsetMs,
        DateTime? silentSince = null,
        ConnectorLastUpload? firstSeen = null,
        List<FeedRecord>? served = null)
    {
        var dated = new List<(DateTime Timestamp, int Mgdl, string PumpTime)>();
        foreach (var sg in data.Sgs ?? [])
        {
            if (sg is not { Kind: "SG" } || string.IsNullOrEmpty(sg.Datetime))
                continue;

            if (CareLinkTimestampParser.ParseSgTimestamp(sg.Datetime, pumpOffsetMs) is { } timestamp)
                dated.Add((timestamp, sg.Sg, sg.Datetime));
            else if (sg.Sg > 0)
                _logger.LogWarning("Could not parse CareLink SG timestamp: {Timestamp}", sg.Datetime);
        }

        var usable = dated.Where(reading => reading.Mgdl > 0).OrderByDescending(reading => reading.Timestamp).ToList();
        if (usable.Count == 0)
            return [];

        if (silentSince is { } lastUpload)
        {
            if (CareLinkPumpSilence.ClockStoodStill(data, dated.Max(reading => reading.Timestamp), pumpOffsetMs, firstSeen))
            {
                served?.AddRange(usable.Select(reading => Served(reading.PumpTime, isUnread: true)));
                return [];
            }

            usable.RemoveAll(reading => reading.Timestamp > lastUpload);
        }

        served?.AddRange(usable.Select(reading => Served(reading.PumpTime, isUnread: false)));
        var deviceName = $"CareLink {data.MedicalDeviceFamily ?? "Unknown"}";
        var trendAt = CareLinkTimestampParser.ParseSgTimestamp(data.LastSG?.Datetime, pumpOffsetMs);

        // The trend is the one of the reading CareLink names as its last, which the list may lack.
        var readings = usable.Select((reading, i) => new SensorGlucose
        {
            Timestamp = reading.Timestamp,
            LegacyId = LegacyIds.Of(reading.Timestamp.ToMills()),
            Device = deviceName,
            Mgdl = reading.Mgdl,
            Direction = i == 0 && reading.Timestamp == trendAt
                ? CareLinkTrendMapper.Map(data.LastSGTrend)
                : GlucoseDirection.None,
        }).ToList();
        if (silentSince is not null)
            readings.ForEach(StoredAfterSilence.Mark);
        return readings;

        // By the pump time as it was sent: while that clock stands still, the time read from it moves at every sync.
        static FeedRecord Served(string pumpTime, bool isUnread) => new(UnreadRecord.KeyOf("sg", pumpTime), At: null, isUnread);
    }
}
