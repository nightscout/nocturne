using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A period in which one alert held a rule back (docs/alerts/engine-semantics.md §7.1): the rule's
/// condition would have been true if it had not waited for that alert.
/// </summary>
[Table("alert_hold_backs")]
public class AlertHoldBackEntity : ITenantScoped, IIdentified
{
    [Key]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>The rule that was held back.</summary>
    [Column("alert_rule_id")]
    public Guid AlertRuleId { get; set; }

    /// <summary>The rule whose alert held it back. No foreign key: the period stays after that rule is deleted.</summary>
    [Column("held_back_by_id")]
    public Guid HeldBackById { get; set; }

    /// <summary>The name <see cref="HeldBackById"/> had when the period began.</summary>
    [Column("held_back_by_name")]
    [MaxLength(ColumnLengths.AlertRule.Name)]
    public string HeldBackByName { get; set; } = string.Empty;

    [Column("started_at")]
    public DateTime StartedAt { get; set; }

    /// <summary>Null while it lasts.</summary>
    [Column("ended_at")]
    public DateTime? EndedAt { get; set; }

    public AlertRuleEntity? AlertRule { get; set; }
}
