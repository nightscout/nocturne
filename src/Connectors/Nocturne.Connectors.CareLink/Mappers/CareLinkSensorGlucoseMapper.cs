using Microsoft.Extensions.Logging;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.CareLink.Utilities;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.CareLink.Mappers;

public class CareLinkSensorGlucoseMapper(ILogger logger)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<CareLinkConnectorConfiguration>();

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>The payload's usable readings, newest first.</summary>
    /// <param name="data">The payload.</param>
    /// <param name="pumpOffsetMs">The offset the sync reads pump times with.</param>
    /// <param name="leftOut">
    /// Takes the time of each usable reading left out because the pump is silent
    /// (<see cref="CareLinkPumpSilence"/>): all of them when its clock stood still, else those dated after
    /// its last upload.
    /// </param>
    public List<SensorGlucose> Map(CareLinkData data, double pumpOffsetMs, List<DateTime>? leftOut = null)
    {
        var dated = new List<(DateTime Timestamp, int Mgdl)>();
        foreach (var sg in data.Sgs ?? [])
        {
            if (sg is not { Kind: "SG" } || string.IsNullOrEmpty(sg.Datetime))
                continue;

            if (CareLinkTimestampParser.ParseSgTimestamp(sg.Datetime, pumpOffsetMs) is { } timestamp)
                dated.Add((timestamp, sg.Sg));
            else if (sg.Sg > 0)
                _logger.LogWarning("Could not parse CareLink SG timestamp: {Timestamp}", sg.Datetime);
        }

        var usable = dated.Where(reading => reading.Mgdl > 0).OrderByDescending(reading => reading.Timestamp).ToList();
        if (usable.Count == 0)
            return [];

        if (CareLinkPumpSilence.SilentSince(data) is { } lastUpload)
        {
            var stoodStill = CareLinkPumpSilence.ClockStoodStill(data, dated.Max(reading => reading.Timestamp), pumpOffsetMs);
            leftOut?.AddRange(usable.Select(reading => reading.Timestamp).Where(IsLeftOut));
            usable.RemoveAll(reading => IsLeftOut(reading.Timestamp));

            bool IsLeftOut(DateTime timestamp) => stoodStill || timestamp > lastUpload;
        }

        var deviceName = $"CareLink {data.MedicalDeviceFamily ?? "Unknown"}";
        var trendAt = CareLinkTimestampParser.ParseSgTimestamp(data.LastSG?.Datetime, pumpOffsetMs);

        // The trend is the one of the reading CareLink names as its last, which the list may lack.
        return usable.Select((reading, i) => new SensorGlucose
        {
            Timestamp = reading.Timestamp,
            LegacyId = LegacyIds.Of(reading.Timestamp.ToMills()),
            Device = deviceName,
            Mgdl = reading.Mgdl,
            Direction = i == 0 && reading.Timestamp == trendAt
                ? CareLinkTrendMapper.Map(data.LastSGTrend)
                : GlucoseDirection.None,
        }).ToList();
    }
}
