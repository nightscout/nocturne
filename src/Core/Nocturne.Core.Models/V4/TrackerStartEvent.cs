using Nocturne.Core.Constants;

namespace Nocturne.Core.Models.V4;

/// <summary>The device event that records a tracker run a person started by hand, and the run it records.</summary>
public static class TrackerStartEvent
{
    private const string StartSuffix = ":start";

    /// <summary>The sync identifier of the event that records the manual start of <paramref name="runId"/>.</summary>
    public static string KeyOf(Guid runId) => $"{runId}{StartSuffix}";

    /// <summary>The run whose manual start <paramref name="deviceEvent"/> records, or null when it records none.</summary>
    public static Guid? RunStartedBy(DeviceEvent deviceEvent) =>
        RunStartedBy(deviceEvent.DataSource, deviceEvent.SyncIdentifier);

    /// <inheritdoc cref="RunStartedBy(DeviceEvent)"/>
    public static Guid? RunStartedBy(string? dataSource, string? syncIdentifier) =>
        dataSource == DataSources.Tracker && syncIdentifier is { } key
        && key.EndsWith(StartSuffix, StringComparison.Ordinal)
        && Guid.TryParse(key.AsSpan(0, key.Length - StartSuffix.Length), out var runId)
            ? runId
            : null;
}
