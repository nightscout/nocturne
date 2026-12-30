using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// An Apple push token that refreshes the widgets of a phone app, registered by the app under its own grant.
/// </summary>
/// <remarks>
/// Row-level security holds a row to its tenant alone, so every query names the person and the grant too.
/// The key is the token within the tenant: one install can hold several tokens, and a phone that follows two sites
/// registers the same token on both. Apart from <see cref="ClientDeviceEntity"/>, whose rows are targets of the alert rules.
/// </remarks>
[Table("widget_push_tokens")]
public class WidgetPushTokenEntity : ITenantScoped, IAuditable
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("subject_id")]
    public Guid SubjectId { get; set; }

    [Column("grant_id")]
    public Guid GrantId { get; set; }

    /// <summary>The app's own id of its install. Several rows can share it.</summary>
    [Required]
    [Column("install_id")]
    [MaxLength(ColumnLengths.WidgetPushToken.InstallId)]
    public string InstallId { get; set; } = string.Empty;

    /// <summary>The token in lowercase hex. It addresses the person's phone.</summary>
    [AuditRedacted]
    [Required]
    [Column("token")]
    [MaxLength(ColumnLengths.WidgetPushToken.Token)]
    public string Token { get; set; } = string.Empty;

    /// <summary>
    /// <see cref="CredentialHash.PushToken"/> of <see cref="Token"/>. The unique key and every lookup read this, so a
    /// query or a key violation never carries the token.
    /// </summary>
    [AuditIgnored]
    [Required]
    [Column("token_hash")]
    [MaxLength(CredentialHash.HexLength)]
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>Which of Apple's two push services the token is for: <c>sandbox</c> or <c>production</c>.</summary>
    [Required]
    [Column("environment")]
    [MaxLength(ColumnLengths.WidgetPushToken.Environment)]
    public string Environment { get; set; } = string.Empty;

    /// <summary>The bundle id of the app, which names the push topic.</summary>
    [Required]
    [Column("app_id")]
    [MaxLength(ColumnLengths.WidgetPushToken.AppId)]
    public string AppId { get; set; } = string.Empty;

    [AuditIgnored]
    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    /// <summary>When the app last registered the token. Ignored by the audit, so registering it again records nothing.</summary>
    [AuditIgnored]
    [Column("last_registered_at")]
    public DateTime LastRegisteredAt { get; set; }

    /// <summary>The time of the newest reading a push was sent for, or null when none was.</summary>
    [AuditIgnored]
    [Column("last_pushed_reading_at")]
    public DateTime? LastPushedReadingAt { get; set; }
}
