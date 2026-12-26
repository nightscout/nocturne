using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Connectors;

/// <summary>
/// The shutdown of a connector's source, served beside a <see cref="ConnectorSyncReason"/> once the
/// shutdown can be why the sync failed. The web app adds its own text for it to the text of the reason.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConnectorSourceEnd>))]
public enum ConnectorSourceEnd
{
    MyLifeCloud,
}

public static class ConnectorSourceEnds
{
    /// <summary>
    /// The day after mylife Cloud ends in the first countries. It can answer for longer in others, so
    /// this never stops a sync.
    /// </summary>
    internal static readonly DateTimeOffset MyLifeCloudEnded = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// The end that can be why a sync of <paramref name="connectorId"/> failed for
    /// <paramref name="reason"/>, or null when there is none or Nocturne did not try the sync.
    /// </summary>
    public static ConnectorSourceEnd? Behind(string connectorId, ConnectorSyncReason? reason, DateTimeOffset now) =>
        connectorId.Equals("mylife", StringComparison.OrdinalIgnoreCase)
        && now >= MyLifeCloudEnded
        && reason is not (ConnectorSyncReason.TurnedOff
            or ConnectorSyncReason.NotSetUp
            or ConnectorSyncReason.ConnectorUnavailable
            or ConnectorSyncReason.AlreadyRunning
            or ConnectorSyncReason.InvalidRange)
            ? ConnectorSourceEnd.MyLifeCloud
            : null;
}
