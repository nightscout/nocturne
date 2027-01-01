using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// The core authorization record: "user X approved app Y for scopes Z."
/// User-to-user shares (followers/caregivers) use the same table with grant_type = follower.
/// </summary>
[Table("oauth_grants")]
public class OAuthGrantEntity : ITenantScoped, IAuditable, IEntityCreated
{
    /// <summary>
    /// Primary key - UUID Version 7
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// Tenant that owns this grant. Every grant is bound to exactly one tenant
    /// so a token issued on one subdomain is never valid on another.
    /// </summary>
    [Required]
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>
    /// Foreign key to the OAuth client (null for direct grants)
    /// </summary>
    [Column("client_id")]
    public Guid? ClientEntityId { get; set; }

    /// <summary>
    /// Foreign key to the subject (user) who approved this grant
    /// </summary>
    [Required]
    [Column("subject_id")]
    public Guid SubjectId { get; set; }

    /// <summary>
    /// Type of grant: app (third-party application) or follower (user-to-user sharing)
    /// </summary>
    [Required]
    [MaxLength(50)]
    [Column("grant_type")]
    public string GrantType { get; set; } = OAuthGrantTypes.App;

    /// <summary>
    /// Granted scopes (stored as JSON string array, e.g. ["glucose.read", "treatments.readwrite"])
    /// </summary>
    [Required]
    [Column("scopes")]
    public List<string> Scopes { get; set; } = new();

    /// <summary>
    /// The roles <see cref="Scopes"/> were worked out from, as the v2 subjects API was given them or as an
    /// imported token had them on its source. Null on a grant made any other way or before this column existed,
    /// and on an imported token whose roles confer something else here. Only shown: a role that changes later
    /// leaves the scopes as they are.
    /// </summary>
    [Column("role_names")]
    public List<string>? RoleNames { get; set; }

    /// <summary>The notes the v2 subjects API was given; null when it was given none.</summary>
    [Column("notes")]
    public string? Notes { get; set; }

    /// <summary>
    /// User-provided friendly name: "Mum's phone", "My xDrip+ on Pixel 9"
    /// </summary>
    [MaxLength(255)]
    [Column("label")]
    public string? Label { get; set; }

    /// <summary>
    /// When this grant was created
    /// </summary>
    [Column("created_at")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When a token from this grant was last used
    /// </summary>
    [Column("last_used_at")]
    public DateTime? LastUsedAt { get; set; }

    /// <summary>
    /// IP address of last request using this grant
    /// </summary>
    [MaxLength(45)]
    [Column("last_used_ip")]
    public string? LastUsedIp { get; set; }

    /// <summary>
    /// User agent of last request using this grant
    /// </summary>
    [Column("last_used_user_agent")]
    public string? LastUsedUserAgent { get; set; }

    /// <summary>
    /// When this grant was revoked (soft delete for audit trail)
    /// </summary>
    [Column("revoked_at")]
    public DateTime? RevokedAt { get; set; }

    /// <summary>
    /// When this grant was dismissed from the UI by the user.
    /// Only applicable to terminal-state grants (revoked or expired).
    /// </summary>
    [Column("dismissed_at")]
    public DateTime? DismissedAt { get; set; }

    /// <summary>
    /// When this grant expires; null means it never does. Guest grants are always given one
    /// (creation + 48h); direct grants carry one when the caller asked for it, and a device
    /// credential carries the end of its maker's access (<see cref="CreatedBySubjectId"/>).
    /// </summary>
    [Column("expires_at")]
    public DateTime? ExpiresAt { get; set; }

    /// <summary>
    /// When a guest grant was first activated (code redeemed).
    /// Null means the code hasn't been used yet.
    /// </summary>
    [Column("activated_at")]
    public DateTime? ActivatedAt { get; set; }

    /// <summary>
    /// IP address of the request that activated this guest grant.
    /// </summary>
    [MaxLength(45)]
    [Column("activated_ip")]
    public string? ActivatedIp { get; set; }

    /// <summary>
    /// User-Agent of the request that activated this guest grant.
    /// </summary>
    [Column("activated_user_agent")]
    public string? ActivatedUserAgent { get; set; }

    /// <summary>
    /// The member who created this grant for another subject: a guest link made on behalf of the
    /// data owner, or a device credential held by the device subject. Null for a grant a subject made
    /// for itself and for a system write.
    /// </summary>
    [Column("created_by_subject_id")]
    public Guid? CreatedBySubjectId { get; set; }

    /// <summary>
    /// SHA-256 hash of the plaintext token (for direct grants only).
    /// Used to look up grants by token without storing the plaintext.
    /// </summary>
    [AuditRedacted]
    [MaxLength(128)]
    [Column("token_hash")]
    public string? TokenHash { get; set; }

    /// <summary>
    /// SHA-1 hex hash of the grant's credential, in the form a Nightscout client sends it.
    /// The legacy Nightscout <c>api-secret</c> protocol pre-hashes the secret with SHA-1 before
    /// transmitting it, so uploaders that use that protocol (Loop, AAPS, Trio, iAPS, xDrip) send
    /// <c>SHA-1(secret)</c> and we must match against this column.
    /// Populated both for migration-seeded grants (the hash of the original Nightscout secret) and
    /// for minted <c>noc_</c> tokens (the hash of the plaintext token), so a single credential
    /// authenticates whether the client sends it verbatim (matched via <see cref="TokenHash"/>) or
    /// pre-hashed (matched here).
    /// </summary>
    [Column("legacy_secret_hash")]
    [MaxLength(128)]
    [AuditRedacted]
    public string? LegacySecretHash { get; set; }

    /// <summary>
    /// The 40-character digest of a Nightscout subject: captured when a classic instance's per-subject
    /// access tokens were imported, or computed for a token the v2 subjects API made. Null on a minted
    /// <c>noc_</c> token.
    /// <para>
    /// Unlike the two hash columns this is matched by prefix, because that is how the source
    /// instance matched it: any 16 to 40 character prefix of the digest is a valid presentation of
    /// the same credential. So this is the credential itself and not a hash of it: it leaves the store
    /// only through <c>IOAuthGrantRepository.GetLegacyTokenDigestsAsync</c>.
    /// <c>LegacyNightscoutToken</c> holds the rule and the derivation.
    /// </para>
    /// </summary>
    [Column("legacy_token_digest")]
    [MaxLength(40)]
    [AuditRedacted]
    public string? LegacyTokenDigest { get; set; }

    /// <summary>
    /// That this credential is held to the last 24 hours of every time-series
    /// category. Recorded per credential rather than per membership because one holder carries
    /// every API token on a tenant, so a flag there cannot say that a follower's phone is
    /// restricted while the same person's other tokens are not.
    /// <para>
    /// <c>MemberScopeMiddleware</c> applies the clamp, combining this flag with the membership's own as
    /// <see cref="Nocturne.Core.Models.Authorization.MemberScopeResolver.IsHistoryClamped(bool, bool, IEnumerable{string})"/> describes.
    /// </para>
    /// </summary>
    [Column("limit_to_24_hours")]
    public bool LimitTo24Hours { get; set; }

    /// <summary>
    /// True when this grant was seeded from a pre-existing Nightscout credential, either the master
    /// API secret or a per-subject access token, rather than minted as a scoped <c>noc_</c> token.
    /// Drives the rotation nudge and the "Legacy" badge in the UI; not part of authentication.
    /// </summary>
    /// <seealso cref="AdoptedLegacyCredential"/>
    [Column("is_migrated")]
    public bool IsMigrated { get; private set; }

    /// <summary>
    /// That a device-code approval has added to this grant. The device flow carries no redirect
    /// URI, so nothing ties the software that started it to the client it names, and once one has
    /// been approved the grant's tokens may belong to anyone holding that public <c>client_id</c>.
    /// Never cleared, for the same reason.
    /// </summary>
    [Column("approved_by_device_code")]
    public bool ApprovedByDeviceCode { get; set; }

    /// <summary>
    /// How far the grant's tokens are known to belong to the app its client names.
    /// </summary>
    /// <seealso cref="ApprovedByDeviceCode"/>
    [NotMapped]
    public OAuthClientIdentity ClientIdentity =>
        KnownOAuthClients.IdentityOf(Client?.IsKnown == true, Client?.SoftwareId, ApprovedByDeviceCode);

    /// <summary>
    /// Whether this grant has been revoked
    /// </summary>
    [NotMapped]
    public bool IsRevoked => RevokedAt.HasValue;

    // Navigation properties

    /// <summary>
    /// The OAuth client this grant is for
    /// </summary>
    public OAuthClientEntity? Client { get; set; }

    /// <summary>
    /// The subject (user) who approved this grant
    /// </summary>
    public SubjectEntity? Subject { get; set; }

    /// <summary>
    /// The member who created this grant (may differ from Subject for guest grants).
    /// </summary>
    public SubjectEntity? CreatedBy { get; set; }

    /// <summary>
    /// Refresh tokens issued under this grant
    /// </summary>
    public ICollection<OAuthRefreshTokenEntity> RefreshTokens { get; set; } =
        new List<OAuthRefreshTokenEntity>();

    /// <summary>
    /// A grant seeded from a credential the instance did not mint: a classic Nightscout site's
    /// master <c>api-secret</c>, or one of its per-subject access tokens. Callers differ only in
    /// which credential column they can fill, so all three are optional individually;
    /// <see cref="TokenHash"/>, <see cref="LegacySecretHash"/> and <see cref="LegacyTokenDigest"/>
    /// each describe the presentation they match.
    /// <para>
    /// This is the only thing that sets <see cref="IsMigrated"/>, which is why that flag has no
    /// public setter. A direct grant is the only kind that can carry one of these credentials, so
    /// <see cref="GrantType"/> is fixed here with it and nothing can make the pair disagree.
    /// </para>
    /// <para>
    /// No <c>AuthAuditEventType.TokenIssued</c> row is written, unlike minting. Nothing was issued:
    /// the holder could already present this exact credential to the source instance, and filing it
    /// as an issuance would have a bulk import claim to have handed out one new credential per
    /// imported subject at the same instant. This row, with its <see cref="CreatedAt"/> and
    /// <see cref="IsMigrated"/>, is the record that the credential was taken on.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentException">
    /// None of the three credential columns was supplied. Such a grant matches no presentation of
    /// anything, so it would sit on the token list as an adopted credential that refuses every
    /// request made with it.
    /// </exception>
    public static OAuthGrantEntity AdoptedLegacyCredential(
        Guid subjectId,
        string label,
        IEnumerable<string> scopes,
        string? tokenHash = null,
        string? legacySecretHash = null,
        string? legacyTokenDigest = null,
        Guid? createdBySubjectId = null,
        DateTime? expiresAt = null,
        IEnumerable<string>? roleNames = null)
    {
        if (tokenHash is null && legacySecretHash is null && legacyTokenDigest is null)
        {
            throw new ArgumentException(
                "An adopted legacy credential needs at least one of tokenHash, legacySecretHash or "
                    + "legacyTokenDigest.");
        }

        return new OAuthGrantEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = subjectId,
            GrantType = OAuthGrantTypes.Direct,
            Scopes = Scope.NormalizeForStorage(scopes),
            Label = label,
            TokenHash = tokenHash,
            LegacySecretHash = legacySecretHash,
            LegacyTokenDigest = legacyTokenDigest,
            CreatedBySubjectId = createdBySubjectId,
            ExpiresAt = expiresAt,
            RoleNames = roleNames?.ToList(),
            IsMigrated = true,
        };
    }
}
