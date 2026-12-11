using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A public year-in-review link: a frozen, stripped snapshot of one person's story or of one slide's card, served
/// to anyone who holds the token at <c>wrapped.{baseDomain}/{token}</c> until <see cref="ExpiresAt"/>. The token
/// resolves through <see cref="WrappedLinkRouteEntity"/>; this row holds only an encrypted copy of it.
/// </summary>
/// <remarks>
/// A revoke or expiry nulls <see cref="Payload"/>, deletes the images and the route, and keeps the row for 30 days
/// so the owners see it as deleted. Hidden from every share and clamped for a history-limited member by
/// <see cref="CreatedAt"/>.
/// </remarks>
[Table("wrapped_links")]
public class WrappedLinkEntity : ITenantScoped, IAuditable
{
    public const string StoryKind = "story";
    public const string CardKind = "card";

    /// <summary>The shape of <see cref="Payload"/> this build writes; see <c>WrappedPublicLink.FormatVersion</c>.</summary>
    public const int CurrentFormatVersion = 1;

    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("created_by_subject_id")]
    public Guid CreatedBySubjectId { get; set; }

    /// <summary><see cref="StoryKind"/> or <see cref="CardKind"/>.</summary>
    [Required]
    [MaxLength(16)]
    [Column("kind")]
    public string Kind { get; set; } = StoryKind;

    [Column("year")]
    public int Year { get; set; }

    /// <summary>The wire name of the slide a card link shows; null for a story link.</summary>
    [MaxLength(32)]
    [Column("slide_kind")]
    public string? SlideKind { get; set; }

    [Column("final")]
    public bool Final { get; set; }

    [Column("format_version")]
    public int FormatVersion { get; set; } = CurrentFormatVersion;

    /// <summary>The stripped story or card as JSON; null once the link is revoked or expired.</summary>
    [AuditRedacted]
    [Column("payload", TypeName = "jsonb")]
    public string? Payload { get; set; }

    [MaxLength(256)]
    [Column("referral_link")]
    public string? ReferralLink { get; set; }

    /// <summary>The token, encrypted; null when the instance has no secret encryption or it failed.</summary>
    [AuditRedacted]
    [Column("token_encrypted")]
    public string? TokenEncrypted { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("expires_at")]
    public DateTime ExpiresAt { get; set; }

    [Column("revoked_at")]
    public DateTime? RevokedAt { get; set; }

    /// <summary>Who deleted the link; null while it works and when it expired.</summary>
    [Column("revoked_by_subject_id")]
    public Guid? RevokedBySubjectId { get; set; }

    public List<WrappedLinkImageEntity> Images { get; set; } = [];
}

/// <summary>One image of a <see cref="WrappedLinkEntity"/>, checked and re-encoded by the server.</summary>
[Table("wrapped_link_images")]
public class WrappedLinkImageEntity : ITenantScoped
{
    public const string CardFormat = "card";
    public const string PreviewFormat = "preview";

    [Column("link_id")]
    public Guid LinkId { get; set; }

    /// <summary><see cref="CardFormat"/> or <see cref="PreviewFormat"/>.</summary>
    [Required]
    [MaxLength(16)]
    [Column("format")]
    public string Format { get; set; } = CardFormat;

    [Required]
    [Column("data")]
    public byte[] Data { get; set; } = [];

    [Required]
    [MaxLength(64)]
    [Column("content_type")]
    public string ContentType { get; set; } = "image/png";

    [Column("byte_size")]
    public int ByteSize { get; set; }

    /// <summary>Lowercase hex SHA-256 of <see cref="Data"/>, served as the ETag.</summary>
    [Required]
    [MaxLength(64)]
    [Column("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [Column("tenant_id")]
    public Guid TenantId { get; set; }
}

/// <summary>
/// Where a public year-in-review token leads: the tenant and link it names. A platform table with no row level
/// security, like <c>tenants.share_token</c>, read before any tenant is known; it holds no health data and only the
/// token's SHA-256.
/// </summary>
[Table("wrapped_link_routes")]
public class WrappedLinkRouteEntity
{
    /// <summary><c>CredentialHash.ShareToken</c> of the token.</summary>
    [Key]
    [MaxLength(64)]
    [Column("token_hash")]
    public string TokenHash { get; set; } = string.Empty;

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("link_id")]
    public Guid LinkId { get; set; }

    [Column("expires_at")]
    public DateTime ExpiresAt { get; set; }
}
