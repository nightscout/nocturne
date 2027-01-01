using System.Text.Json.Serialization;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.ClientDevices;

/// <summary>
/// An actuation intent the alert engine sends to push-mode client devices (the desktop Companion,
/// and any future no-local-engine kind). Delivered live over SignalR on alert open, and also served
/// by the active-intents snapshot so a device that was offline can reconcile on reconnect.
/// </summary>
/// <remarks>
/// The device is the source of *how* to actuate: it honours the intersection of <see cref="Capabilities"/>
/// (what the rule requested) with its own granted capabilities, and respects its local quiet hours.
/// <see cref="ExcursionId"/> is the stable dedup/correlation key across the live event and the snapshot.
/// </remarks>
public class DeviceActionIntent
{
    /// <summary>
    /// Lifecycle phase: <c>opened</c>, <c>resolved</c>, <c>acknowledged</c>, <c>snoozed</c>, or
    /// <c>silenced</c> while a rule that supersedes its rule is open (docs/alerts/engine-semantics.md
    /// §6.5.6) or after Do Not Disturb silenced its opening. Only <c>opened</c> actuates; a
    /// <c>snoozed</c> excursion returns to <c>opened</c> when the snooze lapses, and a <c>silenced</c>
    /// one when it is released or sent again, so a device that withdrew on it actuates again.
    /// </summary>
    public string Intent { get; set; } = "opened";

    /// <summary>The excursion this intent belongs to — the stable correlation/dedup key.</summary>
    public Guid ExcursionId { get; set; }

    /// <summary>Display name of the rule that fired.</summary>
    public string RuleName { get; set; } = string.Empty;

    /// <summary>Severity of the firing rule (drives notification treatment on the device).</summary>
    public AlertRuleSeverity Severity { get; set; } = AlertRuleSeverity.Warning;

    /// <summary>The device kind this intent targets (e.g. <c>companion</c>).</summary>
    public string TargetKind { get; set; } = string.Empty;

    /// <summary>Capabilities the rule requested. The device actuates the subset it actually has.</summary>
    public List<string> Capabilities { get; set; } = [];

    /// <summary>
    /// Whether the excursion has been acknowledged for everyone, or muted by the device's owner. The
    /// device should not re-alarm either way.
    /// </summary>
    public bool Acknowledged { get; set; }

    /// <summary>
    /// What the device owner's acknowledge press does: <c>true</c> acknowledges for everyone,
    /// <c>false</c> mutes for the owner only. Set on the active-intents snapshot, which is per owner;
    /// null on the live push, which is broadcast to the whole tenant.
    /// </summary>
    public bool? AcknowledgesForEveryone { get; set; }

    /// <summary>
    /// Whether a channel of the rule asks for this device kind now. Always so but for an alert screen
    /// (<see cref="DeviceKinds.IsAlertScreen"/>), which gets every open alert and shows one no channel asked
    /// for only from the severity set on the screen.
    /// </summary>
    public bool RequestedByRule { get; set; } = true;

    public DateTime StartedAt { get; set; }

    /// <summary>
    /// Current glucose value (mg/dL) at fire time. Best-effort and live-only: populated on the
    /// real-time push, but null in the reconcile snapshot (which carries no point-in-time reading).
    /// Devices must tolerate it being absent.
    /// </summary>
    public decimal? GlucoseValue { get; set; }

    /// <summary>
    /// Set when glucose was past what the sensor can measure, so <see cref="GlucoseValue"/> is a stand-in and the
    /// device shows LOW or HIGH. Absent otherwise, and in snapshots.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SensorRangeSide? OutsideSensorRange { get; set; }

    /// <summary>Glucose trend direction string. Live-only, like <see cref="GlucoseValue"/>; null in snapshots.</summary>
    public string? Trend { get; set; }
}
