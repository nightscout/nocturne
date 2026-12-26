using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// The message that Nocturne Relay stopped sending alerts, or sends them again, to one fallback channel.
/// A row stands while its message is owed or an outage goes on: a <see cref="RelayNoticeKind.RelayStopped"/>
/// row says who was told, so that only they are told that it is over.
/// </summary>
[Table("relay_notice_deliveries")]
public class RelayNoticeDeliveryEntity : ITenantScoped, IEntityCreated
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("kind")]
    [MaxLength(32)]
    public RelayNoticeKind Kind { get; set; }

    /// <summary>When the outage was recorded (<c>relay_registration.outage_since</c>), which tells it from another.</summary>
    [Column("outage_at")]
    public DateTime OutageAt { get; set; }

    /// <summary>When the relay stopped.</summary>
    [Column("since")]
    public DateTime Since { get; set; }

    /// <summary>Why, a wire name of <c>RelayHold</c>; null on a message that the relay sends again.</summary>
    [Column("cause")]
    [MaxLength(32)]
    public string? Cause { get; set; }

    [Column("channel_type")]
    [MaxLength(32)]
    public ChannelType ChannelType { get; set; }

    [Column("destination")]
    [MaxLength(512)]
    public string Destination { get; set; } = string.Empty;

    /// <summary>"pending" | "delivered" | "owners_owed" | "failed"</summary>
    [Column("status")]
    [MaxLength(16)]
    public string Status { get; set; } = "pending";

    /// <summary>How many times it was handed to its channel.</summary>
    [Column("attempts")]
    public int Attempts { get; set; }

    /// <summary>When it is due to be handed to its channel; null while it waits for a report, and once settled.</summary>
    [Column("next_try_at")]
    public DateTime? NextTryAt { get; set; }

    /// <summary>
    /// When it was last handed to its channel; null again once that certainly failed. So a chat message with no
    /// known outcome keeps it, whatever its status: the people in the chat may have read it.
    /// </summary>
    [Column("handed_over_at")]
    public DateTime? HandedOverAt { get; set; }

    [Column("last_error")]
    [MaxLength(ColumnLengths.AlertDelivery.LastError)]
    public string? LastError { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
