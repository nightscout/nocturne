namespace Nocturne.Core.Models.V4;

/// <summary>
/// What a pump snapshot says of the mode on <see cref="PumpModeLine.Loop"/>: a <see cref="PumpSnapshot.PumpMode"/>
/// a connector set, else the running mode AAPS sends as its status text (<see cref="OrefClosedLoop.AapsModeOf"/>).
/// </summary>
/// <param name="State">The mode; null when the snapshot says that none runs, or when its text is unknown.</param>
/// <param name="Unknown">
/// Whether the text names no listed mode. It is then unknown whether AAPS sent it, so it speaks only against a mode
/// that an AAPS text of the same device reported.
/// </param>
public readonly record struct PumpModeReport(PumpModeState? State, bool Unknown = false)
{
    /// <summary>What the snapshot says; null when it says nothing of the mode, so the mode before it goes on.</summary>
    /// <remarks>
    /// <see cref="PumpModeState.Suspended"/> is never one: a suspension has a line of its own
    /// (<see cref="PumpSnapshotSuspension"/>). A disconnected pump is <see cref="PumpModeState.Off"/>, not suspended: a
    /// person disconnects it on purpose, and a suspension would fire the pump-suspended alert. A stopped loop has no mode
    /// here, since AAPS sends it as an <c>OpenAPS Offline</c> treatment too (<see cref="OfflineMarkers"/>).
    /// </remarks>
    public static PumpModeReport? Of(string? pumpMode, string? pumpStatus)
    {
        if (pumpMode is not null)
        {
            return EnumNames.TryParseDefined<PumpModeState>(pumpMode, out var mode)
                && mode is PumpModeState.Automatic or PumpModeState.Manual
                    ? new(mode)
                    : null;
        }

        if (string.IsNullOrWhiteSpace(pumpStatus))
            return null;

        return OrefClosedLoop.AapsModeOf(pumpStatus) switch
        {
            AapsRunningMode.ClosedLoop => new(PumpModeState.Automatic),
            AapsRunningMode.LowGlucoseSuspend => new(PumpModeState.Limited),
            AapsRunningMode.OpenLoop => new(PumpModeState.Manual),
            AapsRunningMode.PumpDisconnected => new(PumpModeState.Off),
            AapsRunningMode.LoopStopped or AapsRunningMode.PumpSuspended => new(State: null),
            _ => new(State: null, Unknown: true),
        };
    }

    /// <inheritdoc cref="Of(string?, string?)"/>
    public static PumpModeReport? Of(PumpSnapshot snapshot) => Of(snapshot.PumpMode, snapshot.PumpStatus);
}
