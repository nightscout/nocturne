using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tidepool.Mappers;

/// <summary>A finger stick of Tidepool, with what tells a pump's copy of it from a test of its own.</summary>
internal sealed record FingerStick(BGCheck Check, string? DeviceId, bool IsLinked);

/// <summary>Maps <c>smbg</c> records to blood glucose checks, in time order.</summary>
internal sealed class TidepoolFingerStickMapper(ILogger logger, string connectorSource)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TidepoolConnectorConfiguration>();

    public List<FingerStick> Map(TidepoolBgValue[] bgValues) =>
        ConnectorFaults.NonNullRecords(bgValues, logger, connectorSource, "Tidepool finger stick")
            .Where(bg => bg.Type is null or TidepoolConstants.DataTypes.Smbg && !string.IsNullOrEmpty(bg.Id) && bg.Time.HasValue)
            .Select(bg => (Record: bg, Mgdl: TidepoolSensorGlucoseMapper.ConvertToMgdl(bg.Value, bg.Units)))
            .Where(bg => bg.Mgdl > 0)
            .Select(bg => new FingerStick(
                new BGCheck
                {
                    Timestamp = bg.Record.Time!.Value.ToUniversalTime(),
                    LegacyId = LegacyIds.Of(bg.Record.Id),
                    Device = connectorSource,
                    Glucose = bg.Mgdl,
                    Units = GlucoseUnit.MgDl,
                    GlucoseType = bg.Record.SubType == TidepoolConstants.FingerStickSubTypes.Scanned
                        ? GlucoseType.Sensor
                        : GlucoseType.Finger,
                },
                bg.Record.DeviceId,
                bg.Record.SubType == TidepoolConstants.FingerStickSubTypes.Linked))
            .OrderBy(stick => stick.Check.Timestamp)
            .ThenBy(stick => stick.Check.LegacyId, StringComparer.Ordinal)
            .ToList();
}
