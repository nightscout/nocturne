using Nocturne.Core.Constants;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// The stored suspends and resumes the pump-suspension fold reads: those with a legacy id, which a treatment was
/// decomposed into or a connector wrote. The id keys the span a suspend opens
/// (<see cref="PumpSuspensionSpanKeys.OfDeviceEvent"/>), so one sent again finds it.
/// </summary>
public static class PumpSuspensionEvents
{
    /// <summary>
    /// The source whose events are not read. It mirrors another instance's spans too, the suspensions that instance
    /// folded from these events among them.
    /// </summary>
    public const string MirroredSource = DataSources.NocturneRemoteConnector;

    public static readonly IReadOnlyList<DeviceEventType> Types = [DeviceEventType.PumpSuspend, DeviceEventType.PumpResume];

    /// <summary>Whether the fold reads <paramref name="deviceEvent"/>.</summary>
    public static bool Reads(DeviceEvent deviceEvent) =>
        Types.Contains(deviceEvent.EventType)
        && !string.IsNullOrEmpty(deviceEvent.LegacyId)
        && deviceEvent.DataSource != MirroredSource;
}
