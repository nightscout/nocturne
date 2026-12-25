using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// PostgreSQL entity for ClockFace (saved clock face configuration)
/// Stores user-created clock face layouts with drag-and-drop configured elements.
/// The id is the face's public link: anyone holding it reads what the layout shows, without signing in.
/// </summary>
[Table("clock_faces")]
[AuditHashedEntityId]
public class ClockFaceEntity : ITenantScoped, ISystemTimestamped, IEntityCreated, IAuditable
{
    /// <summary>
    /// Identifier of the tenant this clock face belongs to
    /// </summary>
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>
    /// Primary key - UUID v7 serves as unguessable public URL
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// User identifier this clock face belongs to
    /// </summary>
    [Column("user_id")]
    [MaxLength(255)]
    public string UserId { get; set; } = string.Empty;

    /// <summary>
    /// Human-readable name for the clock face
    /// </summary>
    [Column("name")]
    [MaxLength(ColumnLengths.ClockFace.Name)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Clock face configuration as JSONB (rows, elements, settings)
    /// </summary>
    [Column("config", TypeName = "jsonb")]
    [AuditJsonDiff(RedactedKeys = ["backgroundImage"])]
    public string ConfigJson { get; set; } = "{}";

    /// <summary>
    /// When this clock face was created
    /// </summary>
    [Column("created_at")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When this clock face was last updated.
    /// NocturneDbContext stamps this alongside <see cref="SysUpdatedAt"/>, with the same
    /// insert/modify split as <see cref="ISystemTimestamped.SysUpdatedAt"/>.
    /// </summary>
    [AuditIgnored]
    [Column("updated_at")]
    public DateTime? UpdatedAt { get; set; }

    /// <summary>
    /// The newest heartbeat from a screen showing the face's public view, visible or not. Written by
    /// a conditional bulk update, never a tracked save, so a heartbeat neither moves
    /// <see cref="UpdatedAt"/> nor writes an audit row.
    /// </summary>
    [AuditIgnored]
    [Column("last_seen_at")]
    public DateTime? LastSeenAt { get; set; }

    /// <summary>
    /// The latest heartbeat of each screen as a JSON array of <c>ClockScreenHeartbeat</c>, at most
    /// <c>ClockScreenStatus.MaxScreens</c>; null before the first. Written with <see cref="LastSeenAt"/>.
    /// </summary>
    [AuditIgnored]
    [Column("screens", TypeName = "jsonb")]
    public string? ScreensJson { get; set; }

    /// <summary>
    /// System tracking - when the record was created in PostgreSQL
    /// </summary>
    [AuditIgnored]
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// System tracking - when the record was last updated in PostgreSQL
    /// </summary>
    [AuditIgnored]
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; } = DateTime.UtcNow;
}
