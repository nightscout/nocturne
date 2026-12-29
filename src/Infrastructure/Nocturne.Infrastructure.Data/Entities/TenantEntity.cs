using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Represents an isolated tenant (patient data silo) in the multitenant system.
/// Each tenant has its own subdomain and isolated clinical data.
/// </summary>
[Table("tenants")]
public class TenantEntity : ISystemTimestamped
{
    /// <summary>
    /// Unique identifier for the tenant
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// Subdomain identifier, e.g. "rhys" for rhys.nocturnecgm.com
    /// </summary>
    [Column("slug")]
    [MaxLength(64)]
    public string Slug { get; set; } = string.Empty;

    /// <summary>When <see cref="Slug"/> was last changed, or null if it never was.</summary>
    [Column("slug_changed_at")]
    public DateTime? SlugChangedAt { get; set; }

    /// <summary>
    /// Human-readable display name
    /// </summary>
    [Column("display_name")]
    [MaxLength(256)]
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Whether this tenant is active. Inactive tenants return 403.
    /// </summary>
    [Column("is_active")]
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// When the deletion of this tenant began, or null. Some of its rows may be gone, so it is inactive and
    /// cannot be made active again; deleting it again finishes the work (<see cref="Services.TenantDrain"/>).
    /// </summary>
    [Column("deletion_started_at")]
    public DateTime? DeletionStartedAt { get; set; }

    /// <summary>
    /// When glucose data last arrived, by reading time: the newest reading written that was not dated
    /// too far ahead to believe, and never later than the clock at that write. It only advances.
    /// Used by signal loss detection.
    /// </summary>
    [Column("last_reading_at")]
    public DateTime? LastReadingAt { get; set; }

    /// <summary>
    /// Whether unauthenticated users can request access to this tenant.
    /// </summary>
    [Column("allow_access_requests")]
    public bool AllowAccessRequests { get; set; } = true;

    /// <summary>
    /// When the onboarding wizard was completed or skipped. Null = not yet onboarded.
    /// </summary>
    [Column("onboarding_completed_at")]
    public DateTime? OnboardingCompletedAt { get; set; }

    /// <summary>
    /// When the tenant finished an onboarding core that ends on the setup hub. Tenants onboarded
    /// before the hub existed have none, so the dashboard never offers them the hub unasked.
    /// </summary>
    [Column("setup_hub_enrolled_at")]
    public DateTime? SetupHubEnrolledAt { get; set; }

    /// <summary>The setup hub revision at which the owner dismissed the dashboard strip.</summary>
    [Column("setup_strip_dismissed_revision")]
    [MaxLength(ColumnLengths.Tenant.SetupStripDismissedRevision)]
    public string? SetupStripDismissedRevision { get; set; }

    /// <summary>
    /// The onboarder's answer to "who is Nocturne for". Null until answered.
    /// </summary>
    [Column("patient_relationship")]
    [MaxLength(16)]
    public PatientRelationship? PatientRelationship { get; set; }

    /// <summary>
    /// When the person a helper set the tenant up for answered who it is for, replacing the
    /// helper's <see cref="Nocturne.Core.Models.V4.PatientRelationship.Helper"/>. It is all that is left
    /// of the handover once the answer is overwritten, and the helper may still need to step down.
    /// </summary>
    [Column("handed_over_at")]
    public DateTime? HandedOverAt { get; set; }

    /// <summary>
    /// Glucose units ("mg/dl" or "mmol") the owner chose for the tenant, which members who have
    /// not chosen their own and Nightscout clients reading status see. Null until chosen; only an
    /// explicit choice is ever written here.
    /// </summary>
    [Column("default_glucose_units")]
    [MaxLength(8)]
    public string? DefaultGlucoseUnits { get; set; }

    /// <summary>Whether this tenant is a demo instance with synthetic data.</summary>
    [Column("is_demo")]
    public bool IsDemo { get; set; }

    /// <summary>
    /// Whether this tenant's hosts serve the public API documentation (the Scalar reference and
    /// the OpenAPI specs behind it). Off unless the tenant opts in: the reference registers an
    /// OAuth client on the tenant from an unauthenticated request, and most tenants never open it.
    /// </summary>
    [Column("allow_public_docs")]
    public bool AllowPublicDocs { get; set; }

    /// <summary>
    /// SHA-256 hex digest (<see cref="Security.CredentialHash.ShareToken"/>) of the unguessable
    /// token for the tenant's public read-only dashboard, served at {token}.share.{baseDomain}.
    /// Null when public sharing is disabled. This is what an incoming request is resolved by:
    /// the digest is compared, never the token. Rotating replaces the value and evicts the
    /// resolution cache, so the previous link stops resolving.
    /// </summary>
    [Column("share_token")]
    [MaxLength(Security.CredentialHash.HexLength)]
    public string? ShareToken { get; set; }

    /// <summary>
    /// The same token again, AES-256-GCM ciphertext under the instance key
    /// (<c>ISecretEncryptionService</c>); why it is kept and when a live link is still unshowable is
    /// on <see cref="Nocturne.Core.Models.Identity.TenantRecord.ShareTokenEncrypted"/>.
    /// </summary>
    [Column("share_token_encrypted")]
    public string? ShareTokenEncrypted { get; set; }

    /// <summary>When <see cref="ShareToken"/> was last minted or rotated.</summary>
    [Column("share_token_set_at")]
    public DateTime? ShareTokenSetAt { get; set; }

    /// <summary>When the public share link was last accessed. Drives the owner's rotate signal.</summary>
    [Column("share_last_accessed_at")]
    public DateTime? ShareLastAccessedAt { get; set; }

    /// <summary>
    /// The subject the first-run setup owner step created for this tenant, while setup has not
    /// completed as it (<c>ISubjectRepository.FindSetupOwnerCandidateAsync</c>).
    /// </summary>
    [Column("setup_owner_subject_id")]
    public Guid? SetupOwnerSubjectId { get; set; }

    /// <summary>
    /// When the tenant record was created
    /// </summary>
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When the tenant record was last updated
    /// </summary>
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Collection of members belonging to this tenant
    /// </summary>
    public ICollection<TenantMemberEntity> Members { get; set; } = [];

    /// <summary>
    /// Demo configuration (null for non-demo tenants).
    /// </summary>
    public TenantDemoConfigEntity? DemoConfig { get; set; }
}
