using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The one predicate for "a member set this tenant up": the member holds a passkey or an identity
/// at any provider, enabled or not, or has signed in.
/// </summary>
/// <remarks>
/// Setup asks whether the tenant was ever claimed; <see cref="WorkingOidcIdentityFilter"/> asks
/// whether its holder can sign in now. A provider switched off, by an administrator's forced disable
/// or by the configuration sync, strands the members who signed in through it, and the site goes to
/// recovery mode for them (<see cref="OrphanedSubjectFilter"/>). Read here as no credential, it would
/// reopen anonymous first-run setup instead, and whoever ran it first would take the tenant and its
/// data. A provider enabled again also signs that identity in again.
/// </remarks>
public static class SetupCredentialFilter
{
    /// <summary>The identities that count toward setup: every linked identity, at any provider.</summary>
    public static IQueryable<SubjectOidcIdentityEntity> SetupIdentities(this NocturneDbContext db) =>
        db.SubjectOidcIdentities;

    /// <summary>
    /// Those of <paramref name="members"/> who hold a passkey or one of <see cref="SetupIdentities"/>, or who
    /// have signed in: a sign-in needs a credential (<c>SignInCompletion</c> alone stamps it), so one who holds
    /// none now had one that was removed, as an Apple Account deletion does, and is for recovery like the members above.
    /// </summary>
    /// <param name="members">The memberships considered.</param>
    /// <param name="db">The context <paramref name="members"/> is read on.</param>
    public static IQueryable<TenantMemberEntity> WhoHoldSetupCredentials(
        this IQueryable<TenantMemberEntity> members, NocturneDbContext db) =>
        members.Where(m =>
            db.PasskeyCredentials.Any(c => c.SubjectId == m.SubjectId)
            || db.SetupIdentities().Any(i => i.SubjectId == m.SubjectId)
            || m.Subject!.LastLoginAt != null);
}
