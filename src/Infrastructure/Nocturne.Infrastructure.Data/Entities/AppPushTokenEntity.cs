using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Models.LiveActivities;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// An Apple push token that a phone app registered under its own grant, to refresh a part of the app such as its widgets.
/// </summary>
/// <remarks>
/// Row-level security holds a row to its tenant alone, so every query names the person and the grant too.
/// The key is the token of its kind within the tenant: one install can hold several tokens of one kind, and a phone that
/// follows two sites registers the same token on both. Apart from <see cref="ClientDeviceEntity"/>, whose rows are targets of the alert rules.
/// </remarks>
[Table("app_push_tokens")]
public class AppPushTokenEntity : ITenantScoped, IAuditable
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

    /// <summary>What the token refreshes: one of <see cref="AppPushTokenKinds"/>. Plain text, so another kind needs no migration.</summary>
    [Required]
    [Column("kind")]
    [MaxLength(ColumnLengths.AppPushToken.Kind)]
    public string Kind { get; set; } = string.Empty;

    /// <summary>The app's own id of its install. Several rows can share it.</summary>
    [Required]
    [Column("install_id")]
    [MaxLength(ColumnLengths.AppPushToken.InstallId)]
    public string InstallId { get; set; } = string.Empty;

    /// <summary>The token in lowercase hex. It addresses the person's phone.</summary>
    [AuditRedacted]
    [Required]
    [Column("token")]
    [MaxLength(ColumnLengths.AppPushToken.Token)]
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
    [MaxLength(ColumnLengths.AppPushToken.Environment)]
    public string Environment { get; set; } = string.Empty;

    /// <summary>The bundle id of the app, which names the push topic.</summary>
    [Required]
    [Column("app_id")]
    [MaxLength(ColumnLengths.AppPushToken.AppId)]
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

    /// <summary>When the last push was claimed, or null when none was. The gap between pushes counts from here.</summary>
    [AuditIgnored]
    [Column("last_push_at")]
    public DateTime? LastPushAt { get; set; }

    /// <summary>What became of the last push. Written for the kinds of a Live Activity only.</summary>
    [AuditIgnored]
    [Column("last_push_answer")]
    public LiveActivityAnswer LastPushAnswer { get; set; }

    /// <summary>For an update token of a Live Activity: when that activity started. Null for every other kind.</summary>
    [AuditIgnored]
    [Column("activity_started_at")]
    public DateTime? ActivityStartedAt { get; set; }

    /// <summary>For a start token of a Live Activity: <see cref="AppPushTarget.UnansweredStarts"/>. Zero for every other kind.</summary>
    [AuditIgnored]
    [Column("unanswered_starts")]
    public int UnansweredStarts { get; set; }

    /// <summary>For a start token of a Live Activity: <see cref="AppPushTarget.DismissedAt"/>.</summary>
    [AuditIgnored]
    [Column("dismissed_at")]
    public DateTime? DismissedAt { get; set; }

    /// <summary>For a start token of a Live Activity: <see cref="AppPushTarget.TurnedOnAt"/>.</summary>
    [AuditIgnored]
    [Column("turned_on_at")]
    public DateTime? TurnedOnAt { get; set; }
}
