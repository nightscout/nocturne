using System.Runtime.CompilerServices;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// A membership's lock (<see cref="AdvisoryLockExtensions"/>), keyed by tenant and subject so it covers
/// a row that does not exist yet: what every write of a membership holds from before it reads the
/// member's reasons to its commit, so two writers cannot each project from reasons the other is changing.
/// </summary>
/// <remarks>
/// <para>
/// Every write that takes more than one of these locks takes them in the order <see cref="LockRank"/> gives,
/// which <see cref="LockOrder"/> checks: several memberships at once go through <see cref="LockMembershipsAsync"/>.
/// No path waits for one of them while it holds one that comes later, so no two of them can each hold what
/// the other waits for.
/// </para>
/// <para>
/// Every write that may insert a row naming a subject it did not create takes that subject's row
/// <c>FOR KEY SHARE</c> before any of these locks (<see cref="TenantOwnerLock.LockSubjectRowsSharedAsync"/>,
/// in ascending id). Account deletion takes the row <c>FOR UPDATE</c> before any lock, whether or not the
/// subject is active (<see cref="TenantOwnerLock.LockSubjectRowAsync"/>), and then waits for these locks,
/// so a write that held one of them and then inserted a row naming the subject would wait for the
/// deletion through the row's foreign key while the deletion waited for it. Adding a member inserts the
/// membership, and so can a team reason (<see cref="Services.TeamReasons"/>). A write that learns under its
/// locks of a subject it did not lock first gives up before writing and runs again.
/// </para>
/// <para>
/// A subject's sessions (<c>refresh_tokens</c>) are ordered by the subject's row, which comes before any row of
/// theirs. A refresh takes it <c>FOR KEY SHARE</c>, the lock its successor's foreign key would take later, and
/// then locks the presented token, then the replacement it was rotated into, revokes them and inserts the successor
/// (<see cref="Repositories.EfFirstPartyTokenRepository.RedeemSessionTokenAsync"/>). An end of all the subject's sessions,
/// of one or of all others, and the delete of their tokens, take it <c>FOR UPDATE</c> before they read the tokens.
/// So an end waits for each refresh or sign-in under way and then reads the token it stored, and a refresh that
/// waits for an end finds its token revoked and stores none. A sign-in takes the row <c>FOR KEY SHARE</c> before it
/// reads whether the subject still holds the factors and the trusted device it was proved with, and then inserts its
/// token, and a device is trusted under the same lock while its authenticator is held and its session live
/// (<see cref="Repositories.TrustedDeviceRepository.CreateAsync"/>). The end of all other sessions removes the other
/// trusted devices in its own transaction, the removal of an authenticator takes the row <c>FOR UPDATE</c> and removes
/// every device with it, the removal of every trusted device takes it so too, and a provider's account-deleted notice removes the identity with the sessions, so what each
/// removes cannot start a session or trust a device after it. Setup's adoption is the exception: it is serializable,
/// so it reads as of before its wait for the row. A refresh that commits during the wait changed the token the
/// adoption revokes, which fails it as a serialization failure, and its retry reads the successor. A sign-in that
/// commits during the wait changed nothing the adoption writes and stays unseen, so the adoption ends the holder's
/// sessions once more, read committed, after its commit
/// (<see cref="Repositories.SubjectRepository.AdoptForSetupAsync"/>). Taken after the token, the row would make a refresh wait
/// for an account deletion that waits for the token. The prune of old tokens, the clearing of their client
/// details and the trim of the demo visitor's tokens do not hold the subject's row <c>FOR UPDATE</c>, and a refresh that trims already holds its presented
/// token, so no order of the tokens would keep two of them apart: each skips a token that another transaction
/// holds, and waits for none. An end locks the tokens as it reads them, so none can delete one before the end
/// writes it.
/// </para>
/// <para>
/// The writes, each in that order: an approval of a team's access takes the subject rows of the approver
/// and the team's staff, the owners lock, the manager lock and the team access lock, so the approver's
/// owner role, end and limit hold still from its check to its commit. An owner's edit of a team's access and
/// the switch of who decides its staff take the same locks without the owner's row, since they insert no row
/// naming the owner; an owner's decision on one staff member takes that member's row, the owners lock and the
/// team access lock. An owner's stop of one person through every team, set or removed, takes the rows of that
/// person and the owner, the owners lock and the team access lock. It and that person joining another team that
/// follows the site are ordered by the site's team access lock, which each takes first, and again by the
/// membership lock their syncs take before they read; the person's row (<c>KEY SHARE</c>) orders neither. A role edit, and a grant of a role
/// to an account not of this server, take their locks in the order
/// <see cref="Services.MembershipReasons.RefuseRemoteHoldersAsync"/> states; a role deletion takes the owners lock, the
/// team access lock, then the locks of the members who hold it. A staff member joining or being edited
/// takes their row, the team's manager lock and the team access lock of every site the team follows. A
/// manager putting a site or a staff member in a group of the team or taking one out, deleting a group, or
/// setting which people the team's staff reach, takes the rows of the staff it may sync, the team's manager
/// lock and the team access lock of every site it touches; making or renaming a group takes only the manager
/// lock. A group change and a staff member joining the team, and a group change and the switch, are ordered
/// by the manager lock; a group change and a site's stop of one person by the site's team access lock. A
/// site's stop of a team's access, the team's deletion and a staff member's removal take the rows of the staff they
/// may end, then the team's manager lock and the team access lock of each site they touch, the stop after the site's
/// owners lock, so the owner role of whoever stops it holds still. They only remove reasons, but a paused member who
/// loses their last one gets a stop that names them. The demo clinic's provision (<see cref="Repositories.TeamRepository.LockProvisionAsync"/>)
/// takes its staff member's row, the team's manager lock and the team access lock of every site in ascending
/// tenant id, then syncs the member's team reasons there. The startup sync takes one subject's row, then one
/// site's team access lock. A site's deletion takes only its team access lock, before it reads the site. A
/// write that can change whether a subject owns a site, or whether a member may be paused (a role change, a
/// step-down, a removal, an access end, a pause or resume, an invite accepted, a request or an access request approved, a member added by the platform)
/// takes the subject's row, the owners lock and the team access lock, then syncs the subject's team
/// reasons there. Adding a member takes the subject's row before the membership lock, and a caller
/// that takes one of these locks before the add takes the row first; setup's adoption of a provider
/// holder takes the holder's row <c>FOR UPDATE</c>, since it also ends the holder's sessions, before the setup
/// lock and its two membership locks. A consent takes its
/// own lock on the subject and client, then the subject row, then one membership lock
/// (<see cref="Nocturne.Core.Contracts.Auth.IOAuthGrantRepository.LockConsentAsync"/>). The creation of an alert
/// invite or a member invite takes its maker's row, then that one membership lock
/// (<see cref="Repositories.MemberCreations.LockMakerInForceAsync"/>). A member's removal takes that membership's
/// lock before it reads what the member made, so it finds whatever a creation that held the lock first stored. A
/// person's revocation of a member invite takes only its maker's membership lock. A credential a
/// member makes (a device token, a saved Nightscout secret, a guest link, a token an import adopts) takes
/// its maker's row, then their membership lock, before it reads the end it stamps
/// (<see cref="Repositories.MemberCreations.LockMakerAsync(DbUnitOfWork, Core.Models.Authorization.CredentialMaker, CancellationToken)"/>).
/// A guest link's maker has the active links to their data counted under that lock too. A year-in-review link takes
/// its maker's row, then their membership lock, then its site's own count lock, which comes after all of these. A
/// recovery code made for a member takes the member's row, the owners lock and the team access lock, so the caller's
/// access and the member's both hold still from the check to the commit; it changes no membership and takes no
/// membership lock.
/// A keep of a device credential takes its keeper's row, then their membership lock, before it reads their
/// direct reason and updates the credential another member made (<see cref="Repositories.MemberCreations.LockKeeperAsync"/>).
/// Each of these takes the locks of the memberships it changes last. Account deletion takes the subject's
/// row, then the owners locks of its sites (only an active subject's, unless it removes even a last owner),
/// then the manager locks of its teams, then the platform-admin lock
/// (<see cref="PlatformAdminFilter.IsLastActivePlatformAdminAsync"/>), then the team access locks of every
/// site the teams it will remove have access to, then its memberships' locks, so it reads the subject's
/// memberships after a team write that removes one of their reasons commits. Only then does it stop what the subject made, which takes
/// none of these locks, so a write that caps what the subject made under one of them has committed before
/// the deletion writes those rows.
/// </para>
/// <para>
/// A change of the public share (its link, scopes or history) takes the site's owners lock, its team access lock and
/// the Public subject's membership lock, as an edit of that membership through the member list does, then writes the
/// site's <c>tenants</c> row. That row comes after all of these locks. The share token is a unique key, so its update
/// conflicts with the <c>KEY SHARE</c> every insert of a row naming the site takes on it: a write that takes any of
/// those three locks takes them before it writes the row or inserts one that names it.
/// </para>
/// <para>
/// A write made for a member reads that caller's own membership again, takes no lock for it
/// (<see cref="Repositories.TenantMembershipRepository.RequireCallerAsync"/>), and so adds nothing to this order: two
/// people who change each other at once, or one who changes themselves, wait for the site's owners lock and nothing
/// of each other's. Those two locks are enough. Every change to what a direct reason gives, and to a role, holds the
/// site's owners lock, and every change to a team's reason holds its team access lock, so whoever holds both reads a
/// caller no one can change before the commit. A lapse takes only the membership lock, but it stores what the
/// reasons already give. A member's invite, a guest link and a year-in-review link hold their maker's membership lock
/// instead, which every change to their reasons takes; an edit of a role they hold can commit beside it, and then
/// counts as made after the invite or link. The deactivation of a caller's account, or the deletion of an inactive
/// one, takes none of these, and counts as made after the change unless the read sees it.
/// </para>
/// </remarks>
internal static class MembershipLock
{
    internal const int Class = 0x4E4D_4252;

    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    internal static Task LockMembershipAsync(
        this NocturneDbContext db, Guid tenantId, Guid subjectId, CancellationToken ct,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        db.TakeInOrderAsync(
            new RankedLock(LockRank.Membership, AdvisoryLockExtensions.LockKey(tenantId, subjectId), tenantId, subjectId),
            () => db.LockForTransactionAsync(Class, tenantId, subjectId, ct), file, line);

    /// <summary><see cref="LockMembershipAsync"/> for each of <paramref name="memberships"/>, in ascending key.</summary>
    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    internal static async Task LockMembershipsAsync(
        this NocturneDbContext db, IEnumerable<(Guid TenantId, Guid SubjectId)> memberships, CancellationToken ct,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        foreach (var (tenantId, subjectId) in memberships.Distinct().OrderBy(m => AdvisoryLockExtensions.LockKey(m.TenantId, m.SubjectId)))
            await db.LockMembershipAsync(tenantId, subjectId, ct, file, line);
    }
}
