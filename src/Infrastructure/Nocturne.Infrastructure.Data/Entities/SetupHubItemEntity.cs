using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Models.SetupHub;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// One setup hub item listed for a tenant. A row exists from the first time the item is listed,
/// which is what keeps a listed item listed.
/// </summary>
[Table("setup_hub_items")]
public class SetupHubItemEntity : ITenantScoped, ISystemTimestamped
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("item_key")]
    [MaxLength(32)]
    public SetupHubItemKey ItemKey { get; set; }

    [Column("state")]
    [MaxLength(16)]
    public SetupHubItemState State { get; set; }

    /// <summary>
    /// For an item that reviews a record something else wrote, the record the owner confirmed.
    /// Kept by id, so a newer record is not taken as confirmed.
    /// </summary>
    [Column("confirmed_record_id")]
    public Guid? ConfirmedRecordId { get; set; }

    /// <summary>
    /// For the therapy item, the <c>TherapyReview.Revision</c> of the values the owner confirmed. A source can write
    /// other values onto the same record, which the id alone does not show. Null on a confirmation from before this
    /// was stored, which then holds for no values.
    /// </summary>
    [Column("confirmed_revision")]
    [MaxLength(64)]
    public string? ConfirmedRevision { get; set; }

    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; } = DateTime.UtcNow;

    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; } = DateTime.UtcNow;
}
