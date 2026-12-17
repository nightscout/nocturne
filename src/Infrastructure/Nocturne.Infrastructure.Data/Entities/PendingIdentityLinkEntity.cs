using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A provider identity no account holds yet, waiting to be added to the account whose confirmed
/// address the provider asserted, once its owner signs in the usual way. The token the browser
/// holds carries only this row's id, so the identity and the account are what this row recorded,
/// and redemption deletes the row, so one offer adds at most one identity.
/// </summary>
/// <remarks>
/// Not tenant-scoped (identity-level, like <see cref="TotpStepUpTokenEntity"/>), so no RLS applies.
/// The row records the host the offer was made on (<see cref="BoundTenantId"/>), and is redeemable
/// only there. Expired rows are pruned by <c>PendingIdentityLinkCleanupJob</c>.
/// </remarks>
[Table("pending_identity_links")]
public class PendingIdentityLinkEntity
{
    /// <summary>Primary key - UUID Version 7. The id the protected token carries.</summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>The account the identity is offered to.</summary>
    [Column("subject_id")]
    public Guid SubjectId { get; set; }

    /// <summary>The provider that proved the identity.</summary>
    [Column("provider_id")]
    public Guid ProviderId { get; set; }

    /// <summary>The identity's subject claim at the provider.</summary>
    [Required]
    [MaxLength(255)]
    [Column("oidc_subject_id")]
    public string OidcSubjectId { get; set; } = string.Empty;

    /// <summary>The issuer the identity is keyed by, as stored on the provider.</summary>
    [Required]
    [MaxLength(500)]
    [Column("issuer")]
    public string Issuer { get; set; } = string.Empty;

    /// <summary>The verified address the provider asserted, which matched the account's.</summary>
    [Required]
    [MaxLength(255)]
    [Column("email")]
    public string Email { get; set; } = string.Empty;

    /// <summary>
    /// The tenant the offer was made on, or null on a host that resolves no tenant. Redemption
    /// requires the same host.
    /// </summary>
    [Column("bound_tenant_id")]
    public Guid? BoundTenantId { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    /// <summary>When the offer stops being redeemable.</summary>
    [Column("expires_at")]
    public DateTime ExpiresAt { get; set; }

    public SubjectEntity? Subject { get; set; }

    public OidcProviderEntity? Provider { get; set; }
}
