using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// What this server remembers between its daily usage reports to the Nocturne project. One row,
/// platform-level.
/// </summary>
[Table("usage_report_state")]
public class UsageReportStateEntity
{
    public const int SingletonId = 1;

    [Key]
    [Column("id")]
    public int Id { get; set; } = SingletonId;

    /// <summary>The random id the reports carry.</summary>
    [Column("server_id")]
    public Guid ServerId { get; set; }

    /// <summary>The time of day the report goes out, in seconds after 00:00 UTC.</summary>
    [Column("send_second")]
    public int SendSecond { get; set; }

    /// <summary>The UTC day a report was last attempted on, claimed before the send.</summary>
    [Column("attempted_on")]
    public DateOnly? AttemptedOn { get; set; }

    /// <summary>
    /// The last UTC day whose page views were delivered or are never to be sent: a report takes them
    /// from the day after. A day far in the future while the server sends no report.
    /// </summary>
    [Column("page_views_settled_through")]
    public DateOnly PageViewsSettledThrough { get; set; }

    /// <summary>When the last delivered report was sent.</summary>
    [Column("last_sent_at")]
    public DateTime? LastSentAt { get; set; }

    /// <summary>The body of the last delivered report, as it was sent.</summary>
    [Column("last_report")]
    public string? LastReport { get; set; }
}
