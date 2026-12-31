using System.Text.Json.Serialization;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Models.Responses;

public class ActiveExcursionResponse
{
    public Guid Id { get; set; }
    public Guid AlertRuleId { get; set; }
    public string RuleName { get; set; } = string.Empty;
    public AlertConditionType ConditionType { get; set; } = AlertConditionType.Threshold;
    public AlertRuleSeverity Severity { get; set; } = AlertRuleSeverity.Warning;
    public DateTime StartedAt { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public string? AcknowledgedBy { get; set; }

    /// <summary>The app that sent the acknowledgement. Null when it did not name itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcknowledgedApp { get; set; }

    /// <summary>
    /// When the person gave the acknowledgement. <see cref="AcknowledgedAt"/> is when the server received
    /// it, which is later when it was given offline. Null when the client did not say, or said a time in
    /// the future or before the alert opened.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? AcknowledgementGivenAt { get; set; }

    /// <summary>
    /// True when the caller muted this excursion for themselves. It is still unacknowledged for
    /// everyone else.
    /// </summary>
    public bool MutedByCaller { get; set; }

    /// <summary>When the server received the caller's mute. Null when the caller did not mute it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? MutedAt { get; set; }

    /// <summary>The app that sent the caller's mute. Null when it did not name itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MutedApp { get; set; }

    /// <summary>
    /// When the caller gave the mute, which is before <see cref="MutedAt"/> when it was given offline. Null
    /// under the same conditions as <see cref="AcknowledgementGivenAt"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? MuteGivenAt { get; set; }

    /// <summary>
    /// Whether the caller's acknowledgement acknowledges it for everyone rather than muting it for the
    /// caller (<see cref="IAlertAcknowledgementService.AcknowledgesForEveryoneAsync"/>). False for a share
    /// or guest link, which has no subject to mute for and cannot acknowledge.
    /// </summary>
    public bool AcknowledgesForEveryone { get; set; }

    public DateTime? HysteresisStartedAt { get; set; }

    /// <summary>
    /// Set while the rule waits for missing data, so this alert is held open: since when, and the
    /// facts it waits for. After 24 hours of it the alert closes (docs/alerts/engine-semantics.md §6.4).
    /// </summary>
    public AlertHold? Hold { get; set; }

    /// <summary>
    /// Latest <see cref="ActiveInstanceResponse.SnoozedUntil"/> among the active instances; null
    /// when none is snoozed.
    /// </summary>
    public DateTime? SnoozedUntil { get; set; }

    /// <summary>
    /// Since when nothing is sent for it while a rule that supersedes its rule is open, or null when
    /// it is not silent (docs/alerts/engine-semantics.md §6.5.6).
    /// </summary>
    public DateTime? SilencedAt { get; set; }

    /// <summary>
    /// Whether Do Not Disturb holds back its next send, which goes out once Do Not Disturb ends if the alert
    /// still stands and nobody answered it.
    /// </summary>
    public bool HeldByDoNotDisturb { get; set; }

    /// <summary>
    /// What each true forecast and loop condition of the rule, and each true glucose condition whose limit
    /// names a fact, met its comparison with when the alert started. Null when there is none, or the caller
    /// cannot read those values.
    /// </summary>
    public IReadOnlyList<AlertMetPoint>? MetBy { get; set; }

    public List<ActiveInstanceResponse> ActiveInstances { get; set; } = [];

    /// <summary>
    /// Who has recorded seeing it, oldest first: every viewer for a caller with an account, only its
    /// own for a share or guest link.
    /// </summary>
    public List<AlertReceiptResponse> Receipts { get; set; } = [];
}

/// <summary>One viewer's record that they saw an alarm.</summary>
public class AlertReceiptResponse
{
    public AlertActorKind ActorKind { get; set; }

    /// <summary>
    /// The member's name, the guest link's label or the clock face's name; null for the public link.
    /// </summary>
    public string? ActorLabel { get; set; }

    public DateTime SeenAt { get; set; }

    internal static List<AlertReceiptResponse> From(IEnumerable<AlertReceipt> receipts) =>
        receipts.Select(r => new AlertReceiptResponse
        {
            ActorKind = r.ActorKind,
            ActorLabel = r.ActorLabel,
            SeenAt = r.SeenAt,
        }).ToList();
}

public class ActiveInstanceResponse
{
    public Guid Id { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTime TriggeredAt { get; set; }
    /// <summary>The Do Not Disturb scope that holds back a send (<c>dnd:lows</c>, <c>dnd:highs</c>, <c>dnd:all</c>), otherwise null.</summary>
    public string? SuppressionReason { get; set; }

    /// <summary>
    /// End of the snooze in force, or null when the instance is not snoozed — including a snooze
    /// that has lapsed and not yet been swept (<see cref="AlertSnooze.ActiveUntil"/>).
    /// </summary>
    public DateTime? SnoozedUntil { get; set; }

    public int SnoozeCount { get; set; }
}
