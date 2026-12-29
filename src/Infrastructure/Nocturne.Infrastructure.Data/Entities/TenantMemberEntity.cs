using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Join entity linking subjects to tenants (many-to-many).
/// </summary>
[Table("tenant_members")]
public class TenantMemberEntity : ISystemTimestamped
{
    /// <summary>The unique index over a tenant's non-null member usernames.</summary>
    public const string UsernameIndexName = "ix_tenant_members_tenant_username";

    /// <summary>
    /// Unique identifier for the tenant member link
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// Identifier of the tenant
    /// </summary>
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>
    /// Identifier of the subject (user/service)
    /// </summary>
    [Column("subject_id")]
    public Guid SubjectId { get; set; }

    /// <summary>
    /// When the membership was created
    /// </summary>
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When the membership record was last updated
    /// </summary>
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Optional list of direct permissions assigned to this member within the tenant
    /// </summary>
    [Column("direct_permissions", TypeName = "jsonb")]
    public List<string>? DirectPermissions { get; set; }

    /// <summary>
    /// Optional human-readable label for the membership
    /// </summary>
    [Column("label")]
    [MaxLength(255)]
    public string? Label { get; set; }

    /// <summary>
    /// Per-tenant display username for this member
    /// </summary>
    [Column("username")]
    [MaxLength(50)]
    public string? Username { get; set; }

    /// <summary>
    /// Whether this member reads only the last 24 hours of every time-series category. An owner or a
    /// holder of <c>tenant.settings</c> is never clamped, whatever this says.
    /// </summary>
    [Column("limit_to_24_hours")]
    public bool LimitTo24Hours { get; set; } = false;

    /// <summary>
    /// When the membership ends, in UTC; null when it does not. From that instant every access read
    /// treats it as absent (<see cref="Extensions.MembershipLiveness"/>), and nothing is revoked, so a
    /// later date restores the same access. An owner's membership never has one.
    /// </summary>
    [Column("access_ends_at")]
    public DateTime? AccessEndsAt { get; set; }

    /// <summary>
    /// The earliest end, in UTC, of a reason in force that ends before the membership does; null when
    /// no reason can end first. From that instant the row still includes access the reason no longer
    /// gives, so every access read treats it as absent until it is recomputed
    /// (<see cref="Services.MembershipReasons.RecomputeAsync(NocturneDbContext, Guid, Guid, DateTime, CancellationToken)"/>).
    /// </summary>
    [Column("next_reason_lapse_at")]
    public DateTime? NextReasonLapseAt { get; set; }

    /// <summary>
    /// When a member manager paused the membership, in UTC; null when it is not paused. While it is set every
    /// access read treats the membership as absent (<see cref="Extensions.MembershipLiveness"/>), through a team
    /// too, and nothing is revoked, so a resume restores the same access. No other change to the membership clears
    /// it. An owner's membership and a system subject's never have one.
    /// </summary>
    [Column("paused_at")]
    public DateTime? PausedAt { get; set; }

    /// <summary>
    /// Who paused the membership, null when it is not paused or a credential held to no membership did. Not a
    /// foreign key: it may name an account that is gone, so whoever reads it looks the subject up.
    /// </summary>
    [Column("paused_by_subject_id")]
    public Guid? PausedBySubjectId { get; set; }

    /// <summary>
    /// Identifier of the invite used to create this membership, if applicable
    /// </summary>
    [Column("created_from_invite_id")]
    public Guid? CreatedFromInviteId { get; set; }

    /// <summary>
    /// When the member last accessed the tenant
    /// </summary>
    [Column("last_used_at")]
    public DateTime? LastUsedAt { get; set; }

    /// <summary>
    /// IP address of the member's last access
    /// </summary>
    [Column("last_used_ip")]
    [MaxLength(45)]
    public string? LastUsedIp { get; set; }

    /// <summary>
    /// User agent of the member's last access
    /// </summary>
    [Column("last_used_user_agent")]
    public string? LastUsedUserAgent { get; set; }

    /// <summary>
    /// Navigation property to the tenant
    /// </summary>
    public TenantEntity? Tenant { get; set; }

    /// <summary>
    /// Navigation property to the subject
    /// </summary>
    public SubjectEntity? Subject { get; set; }

    /// <summary>
    /// Navigation property to the invite used to create this membership
    /// </summary>
    public MemberInviteEntity? CreatedFromInvite { get; set; }

    /// <summary>
    /// Collection of roles assigned to this member within the tenant
    /// </summary>
    public List<TenantMemberRoleEntity> MemberRoles { get; set; } = [];

    /// <summary>The reasons the member holds its access, whose sum the row stores.</summary>
    public List<TenantMemberReasonEntity> Reasons { get; set; } = [];

    /// <summary>
    /// Whether the effective permissions, as they count for an account of <paramref name="kind"/>
    /// (<see cref="MemberPermissions.Effective"/>) and normalised as member permissions, satisfy
    /// <paramref name="required"/> through <see cref="Scope.Satisfies(IEnumerable{string}, string)"/>.
    /// Only role and direct permissions count: the member-personal device scopes that request
    /// resolution adds for any member with a permission are not included. Requires
    /// <see cref="MemberRoles"/> to be loaded with their roles.
    /// </summary>
    public bool Holds(string required, SubjectKind kind) =>
        Scope.Satisfies(
            Scope.NormalizeMemberPermissions(
                MemberPermissions.Effective(MemberRoles.Select(mr => mr.TenantRole.Permissions), DirectPermissions, kind)),
            required);
}
