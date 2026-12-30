using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;
using NoticeSubjectPointer = Nocturne.Core.Models.NoticeSubjectPointer;
using NotificationSubjectNaming = Nocturne.Core.Models.NotificationSubjectNaming;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="ISubjectRepository"/> over <see cref="NocturneDbContext"/>: one context per call,
/// saving each write, or the caller's <see cref="DbUnitOfWork"/> when constructed over one.
/// </summary>
/// <remarks>
/// Registered transient, like the factory it holds: the authentication middleware, the hub
/// revalidation and the demo refusal resolve it from whatever provider they hold, and a
/// root-resolved repository reads as no one. Writes are tracked reads and saves rather than bulk
/// statements, so a consumer's test on the InMemory provider runs them; the two exceptions, the
/// factor removal's delete inside its serializable transaction and the audit scrub inside the
/// subject delete's, say why.
/// </remarks>
public class SubjectRepository : ISubjectRepository
{
    private readonly INocturneDbContextFactory? _contexts;
    private readonly DbUnitOfWork? _unit;
    private readonly TimeProvider _time;
    private readonly IAccountLinkRoute _linkRoute;

    /// <summary>A repository whose calls each open their own context and save what they write.</summary>
    /// <param name="contexts">Opens the context of each call.</param>
    /// <param name="linkRoute">Decides who cannot sign in (<see cref="OrphanedSubjectFilter"/>).</param>
    /// <param name="time">The clock that stamps each write and decides which login codes and sessions are still live.</param>
    public SubjectRepository(INocturneDbContextFactory contexts, IAccountLinkRoute linkRoute, TimeProvider time)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _linkRoute = linkRoute ?? throw new ArgumentNullException(nameof(linkRoute));
        _time = time;
    }

    /// <summary>
    /// A repository whose calls run on <paramref name="unit"/>, which the caller owns. A write is
    /// staged on the unit and not saved: the owner saves it, so a provisioned owner lands in one
    /// transaction with its tenant and membership. A read tracks its rows, so a write on the same
    /// unit edits the rows it read in place.
    /// </summary>
    /// <param name="unit">The caller's unit of work.</param>
    /// <param name="linkRoute">Decides who cannot sign in (<see cref="OrphanedSubjectFilter"/>).</param>
    /// <param name="time">The clock that stamps each write and decides which login codes and sessions are still live.</param>
    public SubjectRepository(DbUnitOfWork unit, IAccountLinkRoute linkRoute, TimeProvider time)
    {
        _unit = unit ?? throw new ArgumentNullException(nameof(unit));
        _linkRoute = linkRoute ?? throw new ArgumentNullException(nameof(linkRoute));
        _time = time;
    }

    private ValueTask<DbContextLease> OpenAsync(CancellationToken ct) => DbContextLease.OpenAsync(_unit, _contexts, ct);

    private INocturneDbContextFactory Pinnable => _contexts ?? throw new InvalidOperationException(
        "A repository over a unit of work runs on the unit's context and cannot pin another.");

    /// <summary>The factory for a method that commits a transaction of its own, which a unit's owner does instead.</summary>
    private INocturneDbContextFactory Transactional => _contexts ?? throw new InvalidOperationException(
        "A repository over a unit of work runs inside the unit's commit and cannot open a transaction of its own.");

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private Task SaveAsync(NocturneDbContext db, CancellationToken ct) =>
        _unit is null ? db.SaveChangesAsync(ct) : Task.CompletedTask;

    private IQueryable<SubjectEntity> Subjects(NocturneDbContext db) =>
        _unit is null ? db.Subjects.AsNoTracking() : db.Subjects;

    private IQueryable<SubjectEntity> SubjectsWithRoles(NocturneDbContext db) =>
        Subjects(db).Include(s => s.SubjectRoles).ThenInclude(sr => sr.Role);

    /// <inheritdoc/>
    public virtual async Task<Guid> CreateAsync(NewSubject subject, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var id = await StageSubjectAsync(db, subject, ct);
        await SaveAsync(db, ct);
        return id;
    }

    /// <inheritdoc/>
    public virtual async Task<Guid> CreateSetupOwnerAsync(Guid tenantId, NewSubject subject, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var tenant = await db.Tenants.FirstAsync(t => t.Id == tenantId, ct);
        var id = await StageSubjectAsync(db, subject, ct);
        tenant.SetupOwnerSubjectId = id;
        await SaveAsync(db, ct);
        return id;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> RenameSetupOwnerAsync(
        Guid tenantId, Guid subjectId, string name, string username, CancellationToken ct)
    {
        await using var db = await Transactional.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                if (await db.LockSetupOfAsync(tenantId, subjectId, token) is null)
                    return false;

                var change = await ApplyEditAsync(db, subjectId, new SubjectEdit(Name: name, Username: username), token);
                await db.SaveChangesAsync(token);
                return change is SubjectChange.Changed;
            },
            ct: ct);
    }

    private async Task<Guid> StageSubjectAsync(NocturneDbContext db, NewSubject subject, CancellationToken ct)
    {
        var entity = new SubjectEntity
        {
            Id = subject.Id ?? Guid.CreateVersion7(),
            Name = subject.Name,
            Username = subject.Username,
            Notes = subject.Notes,
            IsActive = subject.IsActive,
            IsSystemSubject = subject.IsSystemSubject,
            IsDemoSubject = subject.IsDemoSubject,
            ApprovalStatus = subject.ApprovalStatus,
            AccessRequestMessage = subject.AccessRequestMessage,
            AccessRequestTenantId = subject.AccessRequestTenantId,
        };
        entity.SetEmail(subject.Email);
        if (subject.EmailConfirmedAt is { } confirmedAt)
            entity.ConfirmEmail(subject.Email, NocturneDbContext.AtStoredPrecision(confirmedAt));
        db.Subjects.Add(entity);
        db.NoteInserted(entity.Id);

        if (subject.RoleNames is { Count: > 0 } names)
        {
            var wanted = names.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            var roles = await db.Roles.Where(r => wanted.Contains(r.Name)).ToListAsync(ct);
            foreach (var role in roles.DistinctBy(r => r.Id))
            {
                db.SubjectRoles.Add(new SubjectRoleEntity
                {
                    SubjectId = entity.Id,
                    RoleId = role.Id,
                    AssignedAt = Now,
                });
            }
        }

        if (subject.OidcIdentity is { } link)
        {
            StageOidcIdentity(
                db,
                new NewSubjectOidcIdentity(
                    entity.Id, link.ProviderId, link.OidcSubjectId, link.Issuer, link.Email, link.LinkedAt,
                    link.AccountName, link.UpstreamProvider),
                await RelayClientIdAsync(db, link.ProviderId, ct),
                audit: null);
        }

        return entity.Id;
    }

    /// <inheritdoc/>
    public virtual async Task<SubjectRecord?> GetAsync(Guid subjectId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return ToRecord(await SubjectsWithRoles(lease.Context).FirstOrDefaultAsync(s => s.Id == subjectId, ct));
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<SubjectRecord>> GetManyAsync(IReadOnlyCollection<Guid> subjectIds, CancellationToken ct)
    {
        if (subjectIds.Count == 0)
            return [];

        await using var lease = await OpenAsync(ct);
        var ids = subjectIds.ToList();
        var entities = await Subjects(lease.Context).Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        return entities.Select(e => ToRecord(e)!).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<SubjectRecord?> FindSystemSubjectAsync(string name, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return ToRecord(await SubjectsWithRoles(lease.Context)
            .FirstOrDefaultAsync(s => s.IsSystemSubject && s.Name == name, ct));
    }

    /// <inheritdoc/>
    public virtual Task<SubjectRecord?> FindMemberByUsernameAsync(
        Guid tenantId, string username, bool activeOnly, DateTime now, CancellationToken ct) =>
        MembershipReasons.ReadInForceAsync(_contexts, tenantId, now, async (inForce, token) =>
        {
            await using var lease = await OpenAsync(token);
            var db = lease.Context;
            var named = Subjects(db).Where(s => s.Username == username);
            if (activeOnly)
                named = named.Where(s => s.IsActive);

            var member = await db.TenantMembers.AsNoTracking()
                .Where(inForce)
                .Where(m => m.TenantId == tenantId && named.Any(s => s.Id == m.SubjectId))
                .Select(m => new { m.SubjectId, m.NextReasonLapseAt })
                .FirstOrDefaultAsync(token);
            // Both statements run whether or not the username is a member's, so the number of round
            // trips does not tell a caller which it was.
            var subjectId = member?.SubjectId ?? Guid.Empty;
            var subject = await SubjectsWithRoles(db).FirstOrDefaultAsync(s => s.Id == subjectId, token);
            return member is null
                ? ((SubjectRecord?)null, Guid.Empty, (DateTime?)null)
                : (ToRecord(subject), member.SubjectId, member.NextReasonLapseAt);
        }, ct);

    /// <inheritdoc/>
    public virtual Task<IReadOnlyList<SubjectRecord>> FindMembersByConfirmedEmailAsync(
        Guid tenantId, string email, DateTime now, CancellationToken ct) =>
        MembershipReasons.ReadAllInForceAsync(_contexts, tenantId, now, async (inForce, token) =>
        {
            await using var lease = await OpenAsync(token);
            var db = lease.Context;
            var members = db.TenantMembers.AsNoTracking().Where(inForce).Where(m => m.TenantId == tenantId);
            // The query only narrows to the tenant's confirmed members; whether an address is the one
            // named is decided by EmailAddresses.AreSame below, so no SQL comparison restates it.
            var confirmed = await Subjects(db)
                .ExcludeDemo()
                .OfThisServer()
                .Where(OrphanedSubjectFilter.HoldsConfirmedEmail)
                .Where(s => s.IsActive && !s.IsSystemSubject && members.Any(m => m.SubjectId == s.Id))
                .ToListAsync(token);
            var named = confirmed.Where(s => EmailAddresses.AreSame(s.Email, email)).ToList();
            var ids = named.Select(s => s.Id).ToList();
            var rows = await members
                .Where(m => ids.Contains(m.SubjectId))
                .Select(m => new { m.SubjectId, m.NextReasonLapseAt })
                .ToListAsync(token);
            return ((IReadOnlyList<SubjectRecord>)named.Select(s => ToRecord(s)!).ToList(),
                (IReadOnlyList<(Guid, DateTime?)>)rows.Select(r => (r.SubjectId, r.NextReasonLapseAt)).ToList());
        }, ct);

    /// <inheritdoc/>
    /// <remarks>
    /// SQL narrows by the lower-cased address, and <see cref="EmailAddresses.AreSame"/> decides. A
    /// pair the two foldings disagree on is only ever missed, never matched.
    /// </remarks>
    public virtual async Task<IReadOnlyList<SubjectRecord>> FindByConfirmedEmailAsync(string email, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email))
            return [];

        var lowered = email.Trim().ToLowerInvariant();
        await using var lease = await OpenAsync(ct);
        var candidates = await Subjects(lease.Context)
            .ExcludeDemo()
            .OfThisServer()
            .Where(OrphanedSubjectFilter.HoldsConfirmedEmail)
            .Where(s => s.IsActive && !s.IsSystemSubject && s.Email!.Trim().ToLower() == lowered)
            .ToListAsync(ct);
        return candidates.Where(s => EmailAddresses.AreSame(s.Email, email)).Select(s => ToRecord(s)!).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<SubjectRecord?> FindSetupOwnerCandidateAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await Pinnable.CreateForTenantAsync(tenantId, ct);
        var now = Now;
        var liveCodes = LiveCodes(db.LoginCodes, now, SetupOwnerRefusedCodePurposes);
        var candidates = db.Subjects.AsNoTracking()
            .ExcludeDemo()
            .OfThisServer()
            .Where(s => db.Tenants.Any(t => t.Id == tenantId && t.SetupOwnerSubjectId == s.Id)
                && !s.IsSystemSubject && s.IsActive
                && !db.TotpCredentials.Any(t => t.SubjectId == s.Id)
                && !db.RefreshTokens.Any(t => t.SubjectId == s.Id && t.ExpiresAt > now)
                && !liveCodes.Any(c => c.SubjectId == s.Id))
            .WithoutSignInFactor(db, _linkRoute, db.SetupIdentities());
        return ToRecord(await candidates.FirstOrDefaultAsync(ct));
    }

    /// <summary>The codes of <paramref name="purposes"/> neither redeemed nor expired at <paramref name="now"/>.</summary>
    private static IQueryable<LoginCodeEntity> LiveCodes(
        IQueryable<LoginCodeEntity> codes, DateTime now, LoginCodePurpose[] purposes) =>
        codes.Where(c => c.ConsumedAt == null && c.ExpiresAt > now && purposes.Contains(c.Purpose));

    /// <summary>
    /// The login code purposes that bring an account with no factor back in: a recovery code an
    /// administrator or the operator issued, an emailed recovery link, and the recovery session one
    /// of those starts.
    /// </summary>
    private static readonly LoginCodePurpose[] RecoveryCodePurposes =
    [
        LoginCodePurpose.Recovery, LoginCodePurpose.OperatorRecovery,
        LoginCodePurpose.EmailRecovery, LoginCodePurpose.RecoverySession,
    ];

    /// <summary>
    /// The login code purposes that let their holder into the account: the recovery purposes, and a
    /// login code handed to another browser.
    /// </summary>
    private static readonly LoginCodePurpose[] SetupOwnerRefusedCodePurposes =
        [.. RecoveryCodePurposes, LoginCodePurpose.Login];

    /// <inheritdoc/>
    public virtual async Task<Guid?> FindDeviceSubjectAsync(CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return await lease.Context.FindDeviceSubjectOf(lease.Context.TenantId, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<Guid> EnsureDeviceSubjectAsync(CancellationToken ct)
    {
        await using var db = await Transactional.CreateAsync(ct);
        return await db.DeviceSubjectOf(db.TenantId, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<SubjectRecord>> ListPendingAccessRequestsAsync(CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var entities = await PendingAccessRequests(db, Subjects(db))
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(ct);
        return entities.Select(e => ToRecord(e)!).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<bool> AnyPendingAccessRequestNamedAsync(Guid tenantId, string name, CancellationToken ct)
    {
        await using var db = await Pinnable.CreateSystemPinnedAsync(tenantId, ct);
        return await PendingAccessRequests(db, db.Subjects.AsNoTracking())
            .AnyAsync(s => s.Name == name
                && db.MembershipRequests.Any(r => r.TenantId == tenantId && r.SubjectId == s.Id
                    && r.Status == MembershipRequestRecord.Pending), ct);
    }

    private static IQueryable<SubjectEntity> PendingAccessRequests(NocturneDbContext db, IQueryable<SubjectEntity> subjects) =>
        subjects.Where(s => s.ApprovalStatus == nameof(ApprovalStatus.Pending) && !s.IsSystemSubject
            && db.PasskeyCredentials.Any(c => c.SubjectId == s.Id));

    /// <inheritdoc/>
    public virtual async Task<bool> IsEnrollingSubjectAsync(Guid subjectId, EnrolmentMatch match, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var now = Now;
        return await EnrolmentWithNoCredential(db, subjectId, match, storedPasskeyId: null)
            .Where(s => !db.RefreshTokens.Any(t => t.SubjectId == s.Id && t.ExpiresAt > now))
            .AnyAsync(ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The subject's row is held <c>FOR UPDATE</c> before the check, as account deletion holds it, so
    /// a write that names the subject either commits first and is seen, or waits for the delete.
    /// </remarks>
    public virtual async Task<bool> DeleteAbandonedEnrolmentAsync(
        Guid subjectId, EnrolmentMatch match, Guid storedPasskeyId, string reason, CancellationToken ct)
    {
        await using var db = await Transactional.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                await db.LockSubjectRowAsync(subjectId, token);
                var deleted = await EnrolmentWithNoCredential(db, subjectId, match, storedPasskeyId)
                    .Where(s => !db.TenantMembers.Any(m => m.SubjectId == s.Id))
                    .ExecuteDeleteAsync(token);
                if (deleted != 1)
                    return false;

                AuthAuditRows.StageSubjectDeleted(db, subjectId, reason: reason);
                await db.SaveChangesAsync(token);
                return true;
            },
            verifySucceeded: async (deleted, token) =>
                !deleted || !await db.Subjects.AnyAsync(s => s.Id == subjectId, token),
            ct: ct);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Each batch is one transaction. The subjects' rows are held <c>FOR UPDATE</c> before the rule is asked again,
    /// as <see cref="DeleteAbandonedEnrolmentAsync"/> holds one, so a write that names a subject either commits first
    /// and is seen, or waits for the delete and is refused by its foreign key.
    /// </remarks>
    public virtual async Task<int> DeleteAbandonedEnrolmentsAsync(DateTime createdBefore, int batchSize, CancellationToken ct)
    {
        await using var db = await Transactional.CreatePlatformAsync(ct);
        var deleted = 0;
        var after = Guid.Empty;
        List<Guid> batch;
        do
        {
            batch = await AbandonedEnrolments(db, createdBefore)
                .Where(s => s.Id.CompareTo(after) > 0)
                .OrderBy(s => s.Id)
                .Select(s => s.Id)
                .Take(batchSize)
                .ToListAsync(ct);
            if (batch.Count == 0)
                break;

            after = batch[^1];
            deleted += await db.ExecuteInTransactionJudgedByCommitAsync(
                token => DeleteStillAbandonedAsync(db, batch, createdBefore, token),
                standsWithoutCheck: count => count == 0,
                ct: ct);
        }
        while (batch.Count == batchSize);

        return deleted;
    }

    private static async Task<int> DeleteStillAbandonedAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> candidates, DateTime createdBefore, CancellationToken ct)
    {
        foreach (var candidate in candidates.Order())
            await db.LockSubjectRowAsync(candidate, ct);
        await db.PlanForEachArrayAsync(candidates.Count, ct);

        var abandoned = await AbandonedEnrolments(db, createdBefore)
            .Where(s => candidates.Contains(s.Id))
            .Select(s => s.Id)
            .ToListAsync(ct);
        abandoned = abandoned.Except(await NamedByTenantRowsAsync(db, abandoned, ct)).ToList();
        if (abandoned.Count == 0)
            return 0;

        foreach (var subjectId in abandoned)
            AuthAuditRows.StageSubjectDeleted(db, subjectId, reason: "abandoned_enrolment");
        await db.SaveChangesAsync(ct);
        return await db.Subjects.Where(s => abandoned.Contains(s.Id)).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// The subjects created before <paramref name="createdBefore"/> that still hold only what an anonymous
    /// enrolment's options step writes (<see cref="EnrolmentMatch"/>), as far as the tables without a tenant show:
    /// named by nothing (<see cref="NamedByNothing"/>), with a username and, for an access request, its message, and
    /// no other column a person or another writer fills. The setup owner step writes the same row, and its record on
    /// the tenant tells it apart; a member who was added by hand and removed again is told apart by the audit rows of
    /// that membership. The only audit rows an unfinished enrolment has are of a passkey it stored and took back.
    /// </summary>
    internal static IQueryable<SubjectEntity> AbandonedEnrolments(NocturneDbContext db, DateTime createdBefore) =>
        NamedByNothing(db, db.SubjectOidcIdentities).Where(s => s.CreatedAt < createdBefore
            && ((s.IsActive && s.ApprovalStatus == nameof(ApprovalStatus.Approved) && s.AccessRequestMessage == null)
                || (!s.IsActive && s.ApprovalStatus == nameof(ApprovalStatus.Pending)))
            && s.Username != null && s.Email == null && s.Notes == null && s.OriginalId == null
            && s.PreferredLanguage == null && s.Preferences == null && s.AvatarUrl == null
            && !db.TenantMembers.Any(m => m.SubjectId == s.Id)
            && !db.SubjectRoles.Any(r => r.SubjectId == s.Id)
            && !db.Tenants.Any(t => t.SetupOwnerSubjectId == s.Id)
            && !db.AuthAuditLog.Any(a => (a.TargetSubjectId == s.Id || a.ActorSubjectId == s.Id)
                && a.EventType != AuthAuditEventType.PasskeyAdded && a.EventType != AuthAuditEventType.PasskeyRemoved));

    /// <summary>
    /// <paramref name="subjectId"/> while it is of the kind and under the name <paramref name="match"/>
    /// names, of this server, not a system subject, and holds no identity-provider link, no
    /// authenticator and no passkey but <paramref name="storedPasskeyId"/>.
    /// </summary>
    private static IQueryable<SubjectEntity> EnrolmentWithNoCredential(
        NocturneDbContext db, Guid subjectId, EnrolmentMatch match, Guid? storedPasskeyId)
    {
        var otherPasskeys = storedPasskeyId is { } stored
            ? db.PasskeyCredentials.Where(c => c.Id != stored)
            : db.PasskeyCredentials;

        var subject = db.Subjects.Where(s => s.Id == subjectId);
        var candidates = match switch
        {
            EnrolmentMatch.Invite { Username: var username } => subject.Where(
                s => s.Username == username && s.IsActive && s.ApprovalStatus != nameof(ApprovalStatus.Pending)),
            EnrolmentMatch.AccessRequest { DisplayName: var displayName } => subject.Where(
                s => s.Name == displayName && !s.IsActive && s.ApprovalStatus == nameof(ApprovalStatus.Pending)),
            _ => throw new ArgumentOutOfRangeException(nameof(match)),
        };

        return candidates
            .OfThisServer()
            .Where(s => !s.IsSystemSubject
                && !otherPasskeys.Any(c => c.SubjectId == s.Id)
                && !db.SubjectOidcIdentities.Any(o => o.SubjectId == s.Id)
                && !db.TotpCredentials.Any(t => t.SubjectId == s.Id));
    }

    /// <inheritdoc/>
    public virtual async Task<SubjectChange> UpdateAsync(Guid subjectId, SubjectEdit edit, CancellationToken ct)
    {
        if (edit.IsActive is not false && edit.IsPlatformAdmin is not false)
        {
            await using var lease = await OpenAsync(ct);
            var change = await ApplyEditAsync(lease.Context, subjectId, edit, ct);
            if (change is SubjectChange.Changed)
                await SaveAsync(lease.Context, ct);
            return change;
        }

        if (_unit is not null)
            return await ApplyEditAsync(_unit.Context, subjectId, edit, ct);

        await using var db = await Transactional.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(
            async token =>
            {
                var change = await ApplyEditAsync(db, subjectId, edit, token);
                if (change is SubjectChange.Changed)
                    await db.SaveChangesAsync(token);
                return change;
            },
            ct: ct);
    }

    /// <summary>
    /// Stages <paramref name="edit"/> on the subject. Deactivating an active subject takes the owner
    /// lock of each tenant it belongs to first (<see cref="TenantOwnerLock"/>), and deactivating or
    /// demoting takes the platform-admin lock (<see cref="PlatformAdminFilter"/>), so it runs inside a
    /// transaction.
    /// </summary>
    private async Task<SubjectChange> ApplyEditAsync(
        NocturneDbContext db, Guid subjectId, SubjectEdit edit, CancellationToken ct)
    {
        var entity = await db.Subjects.FirstOrDefaultAsync(s => s.Id == subjectId, ct);
        if (entity is null)
            return new SubjectChange.NotFound();

        if (edit.IsActive is false && entity.IsActive)
        {
            var lastOwnerOf = await db.LockTenantsOfSubjectAsync(subjectId, _linkRoute, ct);
            if (lastOwnerOf.Count > 0)
                return new SubjectChange.LastOwnerOf(lastOwnerOf);
        }

        if ((edit.IsActive is false || edit.IsPlatformAdmin is false)
            && await db.IsLastActivePlatformAdminAsync(subjectId, ct))
            return new SubjectChange.LastActivePlatformAdmin();

        if (edit.Name is not null)
            entity.Name = edit.Name;
        if (edit.Username is not null)
            entity.Username = edit.Username;
        if (edit.Email is not null)
            await StageEmailAsync(db, entity, edit.Email, ct);
        if (edit.IsActive is { } active)
            entity.IsActive = active;
        if (edit.IsPlatformAdmin is { } platformAdmin)
            entity.IsPlatformAdmin = platformAdmin;
        if (edit.ApprovalStatus is not null)
            entity.ApprovalStatus = edit.ApprovalStatus;
        if (edit.PreferredLanguage is not null)
            entity.PreferredLanguage = edit.PreferredLanguage;
        if (edit.Preferences is not null)
            entity.Preferences = edit.Preferences;
        if (edit.LastLoginAt is { } lastLogin)
            entity.LastLoginAt = lastLogin;

        return new SubjectChange.Changed();
    }

    /// <inheritdoc/>
    public virtual async Task<SubjectRecord?> UpdateProfileAsync(Guid subjectId, SubjectProfile profile, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var entity = await db.Subjects
            .Include(s => s.SubjectRoles).ThenInclude(sr => sr.Role)
            .FirstOrDefaultAsync(s => s.Id == subjectId, ct);
        if (entity is null)
            return null;

        entity.Name = profile.Name;
        await StageEmailAsync(db, entity, profile.Email, ct);
        entity.Notes = profile.Notes;

        await SaveAsync(db, ct);
        return ToRecord(entity);
    }

    /// <summary>
    /// Stages <paramref name="email"/> on the subject by the rule of <see cref="SubjectEntity.SetEmail"/>.
    /// A save writes only the columns the tracker saw change, so a changed address whose
    /// confirmation was already null would write the address alone, and a confirmation that
    /// committed in between would then outlive it. Both columns are marked modified whenever the
    /// address changed, so the row always takes the pair this edit holds. The identities offered to
    /// the account for the old address go first.
    /// </summary>
    private static async Task StageEmailAsync(
        NocturneDbContext db, SubjectEntity entity, string? email, CancellationToken ct)
    {
        if (!entity.SetEmail(email))
            return;

        var entry = db.Entry(entity);
        entry.Property(s => s.Email).IsModified = true;
        entry.Property(s => s.EmailConfirmedAt).IsModified = true;
        await DropIdentityOffersAsync(db, entity.Id, ct);
    }

    /// <summary>
    /// Deletes the provider identities offered to the account by the address it is leaving
    /// (<see cref="PendingIdentityLinkEntity"/>). An offer made in between is refused when it is
    /// answered, which reads the address again. The in-memory provider, which only tests use, has no
    /// bulk delete.
    /// </summary>
    private static async Task DropIdentityOffersAsync(NocturneDbContext db, Guid subjectId, CancellationToken ct)
    {
        if (db.Database.IsRelational())
            await db.PendingIdentityLinks.Where(l => l.SubjectId == subjectId).ExecuteDeleteAsync(ct);
    }

    /// <inheritdoc/>
    public virtual Task<EmailConfirmation> ConfirmEmailAsync(
        Guid subjectId, string email, DateTime now, CancellationToken ct) =>
        SetConfirmedEmailAsync(subjectId, email, now, EmailReplacement.None, ct);

    /// <inheritdoc/>
    public virtual async Task<EmailConfirmation> SetConfirmedEmailAsync(
        Guid subjectId, string email, DateTime now, EmailReplacement replace, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var at = NocturneDbContext.AtStoredPrecision(now);
        var address = email.Trim();

        // The statement is an exact compare-and-set on the pair just read, so it states no
        // comparison of its own. One more attempt covers a row that changed underneath.
        for (var attempt = 0; ; attempt++)
        {
            var stored = await db.Subjects.AsNoTracking()
                .Where(s => s.Id == subjectId)
                .Select(s => new { s.Email, s.EmailConfirmedAt, s.Kind })
                .FirstOrDefaultAsync(ct);
            if (stored is null)
                return new EmailConfirmation.NotFound();

            var same = EmailAddresses.AreSame(stored.Email, address);
            if (same && stored.EmailConfirmedAt is { } first)
                return new EmailConfirmation.Confirmed(first);
            if (!same && !Replaces(replace, stored.Email))
                return new EmailConfirmation.AddressMismatch();
            if (!same && !AccountOfThisServer.Is(stored.Kind))
                return new EmailConfirmation.RemoteAccount();
            if (attempt == 2)
                return new EmailConfirmation.Contended();

            var written = same ? stored.Email! : address;
            var updated = await db.Subjects
                .Where(s => s.Id == subjectId && s.Email == stored.Email && s.EmailConfirmedAt == stored.EmailConfirmedAt)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Email, written)
                    .SetProperty(x => x.EmailConfirmedAt, (DateTime?)at)
                    .SetProperty(x => x.UpdatedAt, db.NowAtStoredPrecision()), ct);
            if (updated == 1)
            {
                RefreshTrackedEmail(db, subjectId, written, at);
                if (!same)
                    await DropIdentityOffersAsync(db, subjectId, ct);
                return new EmailConfirmation.Confirmed(
                    at, JustNow: true, ReplacedConfirmed: !same && stored.EmailConfirmedAt is not null);
            }
        }
    }

    private static bool Replaces(EmailReplacement replace, string? stored) => replace switch
    {
        EmailReplacement.Any => true,
        EmailReplacement.Empty => string.IsNullOrWhiteSpace(stored),
        _ => false,
    };

    /// <summary>
    /// <see cref="SetConfirmedEmailAsync"/> bypasses the tracker, so a copy a unit of work holds
    /// would otherwise be written back stale. A reload would drop the unit's staged edits, so only
    /// the pair is brought up to date, unless the unit stages a pair of its own, which overwrites it.
    /// </summary>
    private void RefreshTrackedEmail(NocturneDbContext db, Guid subjectId, string email, DateTime at)
    {
        if (_unit is null
            || db.ChangeTracker.Entries<SubjectEntity>().FirstOrDefault(e => e.Entity.Id == subjectId) is not { } tracked
            || tracked.Property(s => s.EmailConfirmedAt).IsModified
            || tracked.Property(s => s.Email).IsModified)
            return;

        var address = tracked.Property(s => s.Email);
        address.OriginalValue = email;
        address.CurrentValue = email;
        address.IsModified = false;

        var confirmation = tracked.Property(s => s.EmailConfirmedAt);
        confirmation.OriginalValue = at;
        confirmation.CurrentValue = at;
        confirmation.IsModified = false;
    }

    /// <summary>
    /// Deletes the subject on this repository's unit, inside its owner's commit, and in that commit
    /// clears its personal data from the three audit trails, leaving the ids that make them a
    /// pseudonymous record. In <c>auth_audit_log</c> the details go from every row the subject is party
    /// to. In all three, the client address, and the user agent where the table keeps one, go from every
    /// row it acted on, in every tenant. They are the actor's, so another subject's on a row about this
    /// one are kept. The deletion's own row is staged after that and holds neither.
    /// <c>actor_name</c> stays on <c>mutation_audit_log</c> and <c>read_access_log</c>, so
    /// a tenant's owner can still see who changed or read their data. Rows that reference the subject go
    /// with it by cascade.
    /// </summary>
    /// <remarks>
    /// Refused with <see cref="SubjectChange.LastOwnerOf"/> while an active subject is the last owner of
    /// any tenant by <c>TenantOwnerFilter.IsLastOwnerAsync</c>, whether or not the tenant has other
    /// members: the cascade would remove its membership. An inactive subject is never refused, since it
    /// counts as no owner. The check holds the owner lock of each tenant the subject belongs to, in
    /// ascending tenant id, until the delete commits.
    /// <para>
    /// A team the subject is the only member of is deleted with them. A team with other members is
    /// refused with <see cref="SubjectChange.LastManagerOf"/> while the subject is its last manager by
    /// <c>TeamManagerFilter.IsLastManagerAsync</c>. Both hold the manager lock of each team the subject
    /// belongs to, in ascending team id, until the delete commits.
    /// </para>
    /// <para>
    /// Deleting the instance's last active platform admin is refused with
    /// <see cref="SubjectChange.LastActivePlatformAdmin"/>, as <see cref="UpdateAsync"/> refuses it.
    /// </para>
    /// <para>
    /// Once nothing refuses it and every lock is held, <paramref name="stopMadeByOn"/> runs for each
    /// tenant the subject belongs to, with the unit pinned to that tenant, before any membership goes. A
    /// refused delete runs it for none, so what it stages commits with the delete or not at all.
    /// </para>
    /// <para>
    /// A delete answers <see cref="SubjectChange.Changed.RemovedNotices"/> with the notices it removed
    /// from other people.
    /// </para>
    /// </remarks>
    /// <param name="subjectId">The subject to delete.</param>
    /// <param name="evenLastOwner">
    /// Refuses no last owner, and names the tenants the delete leaves without an owner. Each removed
    /// membership is audited with the roles and direct permissions it held, whose details then go with
    /// the account like the rest: anyone can get a session as the demo visitor, so a membership it holds
    /// must go whatever role it carries.
    /// </param>
    /// <param name="stopMadeByOn">Stages and saves the stop of what the subject made on the tenant it is given.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="onlyPending">Answers <see cref="SubjectChange.NotFound"/> for a subject whose access request is not waiting.</param>
    /// <exception cref="InvalidOperationException">The repository is not over a unit.</exception>
    public async Task<SubjectDeletionOutcome> DeleteAsync(
        Guid subjectId, bool evenLastOwner, Func<Guid, CancellationToken, Task> stopMadeByOn, CancellationToken ct,
        bool onlyPending = false)
    {
        var db = (_unit ?? throw new InvalidOperationException(
            "A delete that stops what the subject made runs inside the commit of the unit that stages the stop.")).Context;
        await db.LockSubjectRowAsync(subjectId, ct);
        var entity = await db.Subjects.FirstOrDefaultAsync(s => s.Id == subjectId, ct);
        if (entity is null || (onlyPending && entity.ApprovalStatus != nameof(ApprovalStatus.Pending)))
            return new SubjectDeletionOutcome(new SubjectChange.NotFound(), []);

        IReadOnlyList<LastOwnerTenant> leftWithoutOwner = [];
        if (evenLastOwner)
        {
            leftWithoutOwner = await db.LockTenantsOfSubjectAsync(subjectId, _linkRoute, ct);
        }
        else if (entity.IsActive)
        {
            var lastOwnerOf = await db.LockTenantsOfSubjectAsync(subjectId, _linkRoute, ct);
            if (lastOwnerOf.Count > 0)
                return new SubjectDeletionOutcome(new SubjectChange.LastOwnerOf(lastOwnerOf), []);
        }

        var (soleMemberOf, lastManagerOf) = await db.LockTeamsOfSubjectAsync(subjectId, ct);
        if (lastManagerOf.Count > 0)
            return new SubjectDeletionOutcome(new SubjectChange.LastManagerOf(lastManagerOf), []);

        if (await db.IsLastActivePlatformAdminAsync(subjectId, ct))
            return new SubjectDeletionOutcome(new SubjectChange.LastActivePlatformAdmin(), []);

        await TeamRepository.LockAccessOfTeamsAsync(db, soleMemberOf.Select(t => t.Id).ToList(), ct);
        var ofSubject = db.TenantMembers.Where(m => m.SubjectId == subjectId);
        var memberships = await (evenLastOwner ? ofSubject.Include(m => m.MemberRoles) : ofSubject).ToListAsync(ct);
        await db.LockMembershipsAsync(memberships.Select(m => (m.TenantId, m.SubjectId)), ct);

        // Stopped only once every lock is held: a write that takes one of them before it caps what the
        // subject made then waits for the delete instead of holding a row the delete waits for.
        var trackedBefore = db.ChangeTracker.Entries().Select(e => e.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var tenantId in memberships.Select(m => m.TenantId).Distinct().Order())
        {
            await db.InTenantForTransactionAsync(tenantId, async token =>
            {
                await stopMadeByOn(tenantId, token);
                return true;
            }, ct);
        }

        // Row level security hides each stopped row once its tenant is no longer pinned. Left
        // tracked, the subject's removal below would clear or delete them itself and find no row;
        // the foreign keys do it instead.
        foreach (var entry in db.ChangeTracker.Entries().Where(e => !trackedBefore.Contains(e.Entity)).ToList())
            entry.State = EntityState.Detached;

        // Removed here rather than by the subject's cascade so each membership leaves its removed
        // row; saved before the scrub below, which then clears that row's details like the rest.
        // The teams are staged after that save, so their rows keep their details.
        foreach (var membership in memberships)
        {
            if (evenLastOwner)
                await TenantMembershipRepository.StageRemoveAsync(db, membership, MembershipEndHow.System, ct);
            else
                await MembershipReasons.RemoveMemberAsync(db, membership, MembershipEndHow.AccountDeleted, ct);
        }
        await db.SaveChangesAsync(ct);

        foreach (var team in soleMemberOf)
            await TeamRepository.RemoveAsync(db, team, ct);

        // One statement per column set: the audit trail of a long-lived subject is every
        // sign-in it ever made, which is not loaded into the tracker to null two columns.
        await db.AuthAuditLog
            .Where(a => a.ActorSubjectId == subjectId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.IpAddress, (string?)null)
                .SetProperty(a => a.UserAgent, (string?)null), ct);
        await db.AuthAuditLog
            .Where(a => a.TargetSubjectId == subjectId || a.ActorSubjectId == subjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.DetailsJson, (string?)null), ct);

        db.Subjects.Remove(entity);
        AuthAuditRows.StageSubjectDeleted(db, subjectId);
        await db.SaveChangesAsync(ct);

        var removed = await ScrubTenantRowsAsync(db, subjectId, ct);
        return new SubjectDeletionOutcome(new SubjectChange.Changed { RemovedNotices = removed }, leftWithoutOwner);
    }

    /// <summary>
    /// Clears the subject's client address and user agent from the audit trail of every tenant, not
    /// only those it still belongs to: a member removed earlier, or a platform admin who never
    /// joined, has rows there too. Removes the subject's membership requests there as well, which
    /// carry its own message and would otherwise sit in an owner's list naming no one, the notices
    /// <see cref="NotificationSubjectNaming"/> declares as naming the subject, and the notices the
    /// subject held, which nobody can read once it is gone. Returns the removed notices someone else
    /// held. The subject's own are left out: its sessions end with the account.
    /// </summary>
    /// <remarks>
    /// Every table the loop writes forces row level security, so each tenant's statements run with its
    /// id set local to the transaction, which the commit discards. The tenant query filter reads the
    /// context's tenant, so it is lifted and the tenant named in the predicate. The notice delete also
    /// lifts the member history clamp, which would otherwise hide the older notices from it. Runs after
    /// the subject delete, so the last tenant set governs no other statement. Only PostgreSQL translates
    /// the metadata match (<see cref="NamedInMetadata"/>); the other providers serve tests.
    /// </remarks>
    private static async Task<List<RemovedNotice>> ScrubTenantRowsAsync(NocturneDbContext db, Guid subjectId, CancellationToken ct)
    {
        var tenantIds = await db.Tenants.AsNoTracking().Select(t => t.Id).ToListAsync(ct);
        var subjectKey = subjectId.ToString();
        var removed = new List<RemovedNotice>();
        foreach (var tenantId in tenantIds)
        {
            if (db.Database.IsNpgsql())
            {
                await db.Database.ExecuteSqlRawAsync(
                    "SELECT set_config('app.current_tenant_id', {0}, true)", [tenantId.ToString()], ct);
            }

            await db.MutationAuditLog
                .IgnoreQueryFilters([NocturneDbContext.TenantFilterKey])
                .Where(a => a.TenantId == tenantId && a.ActorSubjectId == subjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.IpAddress, (string?)null), ct);
            await db.ReadAccessLog
                .IgnoreQueryFilters([NocturneDbContext.TenantFilterKey])
                .Where(a => a.TenantId == tenantId && a.ActorSubjectId == subjectId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(a => a.IpAddress, (string?)null)
                    .SetProperty(a => a.UserAgent, (string?)null), ct);

            var requests = db.MembershipRequests
                .IgnoreQueryFilters([NocturneDbContext.TenantFilterKey])
                .Where(r => r.TenantId == tenantId && r.SubjectId == subjectId);
            var requestIds = (await requests.Select(r => r.Id).ToListAsync(ct)).Select(id => id.ToString()).ToList();
            var tenantNotices = db.InAppNotifications
                .IgnoreQueryFilters([NocturneDbContext.TenantFilterKey])
                .Where(n => n.TenantId == tenantId);
            var named = tenantNotices
                .Where(n => n.UserId == subjectKey
                    || (n.SourceId != null
                        && NotificationSubjectNaming.PointingAtRequests.Contains(n.Type)
                        && requestIds.Contains(n.SourceId)));
            var othersHeld = await db.WriteWithHistoryClampLiftedAsync(
                async token =>
                {
                    var held = await RemoveNoticesAsync(named, subjectKey, token);
                    if (db.Database.IsNpgsql())
                        held.AddRange(await RemoveNoticesAsync(NamedInMetadata(tenantNotices, subjectId), subjectKey, token));
                    return held;
                },
                ct);
            removed.AddRange(othersHeld.Select(n => new RemovedNotice(tenantId, n.UserId, InAppNotificationMapper.ToDomain(n).ToDto(shownInBell: false, raisedOnDevice: false))));
            await requests.ExecuteDeleteAsync(ct);
        }

        return removed;
    }

    /// <summary>
    /// Deletes <paramref name="notices"/> by the ids read, so every notice deleted is reported, and
    /// returns those someone other than <paramref name="subjectKey"/> held.
    /// </summary>
    private static async Task<List<InAppNotificationEntity>> RemoveNoticesAsync(
        IQueryable<InAppNotificationEntity> notices, string subjectKey, CancellationToken ct)
    {
        var read = await notices.AsNoTracking().ToListAsync(ct);
        var ids = read.Select(n => n.Id).ToList();
        await notices.Where(n => ids.Contains(n.Id)).ExecuteDeleteAsync(ct);
        return read.Where(n => n.UserId != subjectKey).ToList();
    }

    /// <summary>The <see cref="NoticeSubjectPointer.MetadataSubject"/> notices whose metadata names <paramref name="subjectId"/>.</summary>
    private static IQueryable<InAppNotificationEntity> NamedInMetadata(
        IQueryable<InAppNotificationEntity> notices, Guid subjectId)
    {
        var member = MetadataProbe(NotificationSubjectNaming.MemberSubjectIdKey, subjectId);
        var adder = MetadataProbe(NotificationSubjectNaming.AddedBySubjectIdKey, subjectId);
        return notices.Where(n => NotificationSubjectNaming.PointingAtMetadata.Contains(n.Type)
            && n.MetadataJson != null
            && (EF.Functions.JsonContains(n.MetadataJson, member) || EF.Functions.JsonContains(n.MetadataJson, adder)));
    }

    private static string MetadataProbe(string key, Guid subjectId) =>
        JsonSerializer.Serialize(new Dictionary<string, string> { [key] = subjectId.ToString() });

    /// <inheritdoc/>
    public virtual async Task<bool?> IsDemoSubjectAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await Pinnable.CreatePlatformAsync(ct);
        return await db.Subjects.AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => (bool?)s.IsDemoSubject)
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> IsPlatformAdminAsync(Guid subjectId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var state = await lease.Context.Subjects.AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => new SubjectSignInState(s.IsActive, s.IsPlatformAdmin, s.Kind))
            .FirstOrDefaultAsync(ct);
        return state?.IsActivePlatformAdmin ?? false;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> AnyPlatformAdminAsync(CancellationToken ct)
    {
        await using var db = await Pinnable.CreatePlatformAsync(ct);
        return await PlatformAdmins(db).AnyAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<int> GrantPlatformAdminAsync(IReadOnlyCollection<Guid> subjectIds, CancellationToken ct)
    {
        if (subjectIds.Count == 0)
            return 0;

        await using var db = await Pinnable.CreatePlatformAsync(ct);
        var ids = subjectIds.ToList();
        var subjects = await db.Subjects.OfThisServer().Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        foreach (var subject in subjects)
            subject.IsPlatformAdmin = true;

        await db.SaveChangesAsync(ct);
        return subjects.Count;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> EveryPlatformAdminIsStrandedAsync(CancellationToken ct)
    {
        await using var db = await Pinnable.CreatePlatformAsync(ct);
        return await LoadStrandedPlatformAdminsAsync(db, ct) is { Count: > 0 };
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<Guid>> ReplaceStrandedPlatformAdminsAsync(Guid successorId, CancellationToken ct)
    {
        await using var db = await Pinnable.CreatePlatformAsync(ct);
        if (await LoadStrandedPlatformAdminsAsync(db, ct) is not { Count: > 0 } stranded)
            return [];

        var successor = await db.Subjects.WhoCanSignIn(db, _linkRoute)
            .FirstOrDefaultAsync(s => s.Id == successorId, ct);
        if (successor is null)
            return [];

        foreach (var subject in stranded)
            subject.IsPlatformAdmin = false;
        successor.IsPlatformAdmin = true;

        await db.SaveChangesAsync(ct);
        return stranded.Select(s => s.Id).ToList();
    }

    /// <summary>
    /// The platform admins, tracked, when every one of them is stranded
    /// (<see cref="ISubjectRepository.ReplaceStrandedPlatformAdminsAsync"/>); empty when there are
    /// none, null when any is not stranded.
    /// </summary>
    private async Task<List<SubjectEntity>?> LoadStrandedPlatformAdminsAsync(NocturneDbContext db, CancellationToken ct)
    {
        var admins = PlatformAdmins(db);
        var reachable = admins.WhoCanSignIn(db, _linkRoute, db.SubjectOidcIdentities);
        if (await reachable.AnyAsync(ct))
            return null;

        var stranded = await admins.Where(s => !reachable.Any(r => r.Id == s.Id)).ToListAsync(ct);
        foreach (var codeHolder in stranded.Where(OrphanedSubjectFilter.IsStanding))
        {
            if (await HoldsPendingRecoveryAsync(codeHolder.Id, ct))
                return null;
        }

        return stranded;
    }

    /// <summary>
    /// The subjects flagged platform admin that may act as one: accounts of this server only, as
    /// <see cref="SubjectSignInState.IsActivePlatformAdmin"/> reads a loaded row.
    /// </summary>
    private static IQueryable<SubjectEntity> PlatformAdmins(NocturneDbContext db) =>
        db.Subjects.OfThisServer().Where(s => s.IsPlatformAdmin);

    /// <summary>
    /// Whether the subject holds an unredeemed, unexpired recovery code or recovery session on any
    /// tenant it belongs to. Each tenant is read under its own pin, since a code is tenant-scoped.
    /// </summary>
    private async Task<bool> HoldsPendingRecoveryAsync(Guid subjectId, CancellationToken ct)
    {
        List<Guid> tenantIds;
        await using (var memberships = await Pinnable.CreateForSubjectAsync(subjectId, ct))
            tenantIds = await memberships.TenantMembers.AsNoTracking().TenantIdsOf(subjectId).ToListAsync(ct);

        var now = Now;
        foreach (var tenantId in tenantIds)
        {
            await using var db = await Pinnable.CreateForTenantAsync(tenantId, ct);
            if (await LiveCodes(db.LoginCodes, now, RecoveryCodePurposes).AnyAsync(c => c.SubjectId == subjectId, ct))
                return true;
        }

        return false;
    }

    /// <inheritdoc/>
    public virtual async Task<SubjectSignInState?> GetSignInStateAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await Pinnable.CreateForSubjectAsync(subjectId, ct);
        return await db.Subjects.AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => new SubjectSignInState(s.IsActive, s.IsPlatformAdmin, s.Kind))
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<Role>> GetRolesAsync(Guid subjectId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var roles = await lease.Context.SubjectRoles.AsNoTracking()
            .Where(sr => sr.SubjectId == subjectId)
            .Select(sr => sr.Role!)
            .ToListAsync(ct);
        return roles.Select(RoleMapper.ToDomainModel).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<RoleAssignment> AssignRoleAsync(
        Guid subjectId, string roleName, Guid? assignedBy, DateTime now, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var role = await db.Roles.AsNoTracking().FirstOrDefaultAsync(r => r.Name == roleName, ct);
        if (role is null)
            return RoleAssignment.RoleNotFound;

        if (await db.SubjectRoles.AnyAsync(sr => sr.SubjectId == subjectId && sr.RoleId == role.Id, ct))
            return RoleAssignment.AlreadyAssigned;

        db.SubjectRoles.Add(new SubjectRoleEntity
        {
            SubjectId = subjectId,
            RoleId = role.Id,
            AssignedAt = now,
            AssignedById = assignedBy,
        });
        await SaveAsync(db, ct);
        return RoleAssignment.Assigned;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> RemoveRoleAsync(Guid subjectId, string roleName, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var assignments = await db.SubjectRoles
            .Where(sr => sr.SubjectId == subjectId && sr.Role!.Name == roleName)
            .ToListAsync(ct);
        if (assignments.Count == 0)
            return false;

        db.SubjectRoles.RemoveRange(assignments);
        await SaveAsync(db, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<SubjectOidcIdentity>> GetOidcIdentitiesAsync(Guid subjectId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var identities = await lease.Context.SubjectOidcIdentities.AsNoTracking()
            .Include(x => x.Provider)
            .Where(x => x.SubjectId == subjectId)
            .OrderBy(x => x.LinkedAt)
            .ToListAsync(ct);
        return identities.Select(ToIdentity).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<OidcIdentityMatch?> FindByOidcIdentityAsync(string oidcSubjectId, string issuer, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var identities = _unit is null
            ? lease.Context.SubjectOidcIdentities.AsNoTracking()
            : lease.Context.SubjectOidcIdentities;
        var identity = await identities
            .Include(x => x.Provider)
            .Include(x => x.Subject!).ThenInclude(s => s.SubjectRoles).ThenInclude(sr => sr.Role)
            .FirstOrDefaultAsync(x => x.OidcSubjectId == oidcSubjectId && x.Issuer == issuer, ct);
        return identity?.Subject is null ? null : new OidcIdentityMatch(ToIdentity(identity), ToRecord(identity.Subject)!);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A Nocturne Relay identity replaces the subject's relay identities issued to an earlier client id,
    /// which never sign in again.
    /// </remarks>
    public virtual async Task<Guid> AddOidcIdentityAsync(
        NewSubjectOidcIdentity identity, CancellationToken ct, OidcLinkAudit? audit = null)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var clientId = await RelayClientIdAsync(db, identity.ProviderId, ct);
        if (clientId is not null)
        {
            var replaced = await db.SubjectOidcIdentities
                .Where(i => i.SubjectId == identity.SubjectId && i.ProviderId == identity.ProviderId && i.ClientId != clientId)
                .ToListAsync(ct);
            db.SubjectOidcIdentities.RemoveRange(replaced);
            foreach (var old in replaced)
            {
                CredentialAudit.StageIdentityUnlinked(
                    db, old.SubjectId, old.Id, old.ProviderId, audit?.TenantId, OidcIdentityAuditMethod.RelayReplaced);
            }
        }

        var id = StageOidcIdentity(db, identity, clientId, audit);
        await SaveAsync(db, ct);
        return id;
    }

    /// <inheritdoc/>
    /// <remarks>Nocturne Relay cannot set up an owner, so no client id is bound here.</remarks>
    public virtual Task<Guid?> AddSetupOwnerOidcIdentityAsync(Guid tenantId, NewSubjectOidcIdentity identity, CancellationToken ct) =>
        SetupOwnerClaim.StoreClaimingSetupAsync(
            Transactional,
            tenantId,
            identity.SubjectId,
            db => StageOidcIdentity(db, identity, clientId: null, new OidcLinkAudit(tenantId)),
            (db, id, token) => db.SubjectOidcIdentities.AnyAsync(o => o.Id == id, token),
            ct);

    private static Guid StageOidcIdentity(
        NocturneDbContext db, NewSubjectOidcIdentity identity, string? clientId, OidcLinkAudit? audit)
    {
        var entity = new SubjectOidcIdentityEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = identity.SubjectId,
            ProviderId = identity.ProviderId,
            OidcSubjectId = identity.OidcSubjectId,
            Issuer = identity.Issuer,
            ClientId = clientId,
            UpstreamProvider = identity.UpstreamProvider,
            Email = identity.Email,
            LoginName = identity.AccountName?.LoginName,
            DisplayName = identity.AccountName?.DisplayName,
            LinkedAt = identity.LinkedAt,
        };
        db.SubjectOidcIdentities.Add(entity);
        CredentialAudit.StageIdentityLinked(db, entity.SubjectId, entity.Id, entity.ProviderId, audit);
        return entity.Id;
    }

    /// <summary>
    /// The client id a new identity of <paramref name="providerId"/> is issued to: the Nocturne Relay
    /// row's (<see cref="SubjectOidcIdentityEntity.ClientId"/>), else null.
    /// </summary>
    private static Task<string?> RelayClientIdAsync(NocturneDbContext db, Guid providerId, CancellationToken ct) =>
        db.OidcProviders.AsNoTracking()
            .Where(p => p.Id == providerId && p.ProviderType == OidcProvider.NocturneRelayType)
            .Select(p => (string?)p.ClientId)
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc/>
    public virtual async Task<bool> TouchOidcIdentityAsync(
        Guid identityId, DateTime now, string? email, OidcAccountName? accountName, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var entity = await db.SubjectOidcIdentities.FirstOrDefaultAsync(x => x.Id == identityId, ct);
        if (entity is null)
            return false;

        entity.LastUsedAt = now;
        if (!string.IsNullOrEmpty(email) && entity.Email != email)
            entity.Email = email;
        if (accountName is not null)
            (entity.LoginName, entity.DisplayName) = (accountName.LoginName, accountName.DisplayName);
        await SaveAsync(db, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> SetOidcIdentityEmailAsync(Guid identityId, string email, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var entity = await db.SubjectOidcIdentities.FirstOrDefaultAsync(x => x.Id == identityId, ct);
        if (entity is null)
            return false;

        entity.Email = email;
        await SaveAsync(db, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> SetProviderRefreshTokenAsync(
        string oidcSubjectId, string issuer, byte[]? tokenEncrypted, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var entity = await db.SubjectOidcIdentities.FirstOrDefaultAsync(
            x => x.OidcSubjectId == oidcSubjectId && x.Issuer == issuer, ct);
        if (entity is null)
            return false;

        entity.ProviderRefreshTokenEncrypted = tokenEncrypted;
        await SaveAsync(db, ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<KeptProviderRefreshToken>> GetProviderRefreshTokensAsync(
        Guid subjectId, Guid? identityId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return await lease.Context.SubjectOidcIdentities.AsNoTracking()
            .Where(i => i.SubjectId == subjectId && i.ProviderRefreshTokenEncrypted != null)
            .Where(i => identityId == null || i.Id == identityId)
            .Select(i => new KeptProviderRefreshToken(i.ProviderId, i.ProviderRefreshTokenEncrypted!))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> RemoveDeadOidcIdentityAsync(Guid identityId, string appleEvent, CancellationToken ct)
    {
        await using var db = await Transactional.CreateAsync(ct);
        var identities = db.SubjectOidcIdentities.Where(i => i.Id == identityId);
        if (await identities.Select(i => (Guid?)i.SubjectId).FirstOrDefaultAsync(ct) is not { } subjectId)
            return false;

        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                // Before the identity is read again: a second notification that waited here finds it gone.
                await EfFirstPartyTokenRepository.StageRevokeAllForSubjectAsync(db, subjectId, $"Apple {appleEvent}", token);
                if (await identities.FirstOrDefaultAsync(token) is not { } identity)
                    return false;

                db.SubjectOidcIdentities.Remove(identity);
                CredentialAudit.StageIdentityUnlinked(
                    db, subjectId, identityId, identity.ProviderId,
                    method: OidcIdentityAuditMethod.AppleNotification, appleEvent: appleEvent);
                await db.SaveChangesAsync(token);
                return true;
            },
            standsWithoutCheck: removed => !removed,
            ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> AdoptForSetupAsync(
        Guid createdId, Guid holderId, Guid identityId, string tenantSlug, CancellationToken ct)
    {
        await using var db = await Transactional.CreateAsync(ct);
        if (db.HistoryClamped || db.IsShareContext || createdId == holderId)
            return false;

        const string adopted = "Adopted as the setup owner";
        var committed = await db.ExecuteInTransactionJudgedByCommitAsync(async token =>
        {
            // The membership it adds names the holder and the holder's sessions end, so the holder's row
            // comes, exclusively, before the setup and membership locks (MembershipLock): a deletion of the
            // holder either finishes first, and the retry finds no holder, or waits for this commit.
            await db.LockSubjectRowAsync(holderId, token);

            var tenantId = await db.Tenants.AsNoTracking()
                .Where(t => t.Slug == tenantSlug).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(token);
            // Still serializable: the setup lock orders setup stores only, and the holder's and the
            // created subject's rows are read by predicates that other writers take no lock for. The
            // snapshot is taken before the lock is granted, so a store that committed in between
            // fails this transaction's write of the tenant row as a serialization failure, and the
            // retry reads the ended record.
            if (tenantId is null || !await db.ClaimSetupAsync(tenantId.Value, createdId, token))
                return false;

            var holder = await AdoptableBySetup(db, identityId).FirstOrDefaultAsync(s => s.Id == holderId, token);
            var memberships = await db.TenantMembers.Include(m => m.MemberRoles)
                .Where(m => m.SubjectId == createdId).Take(2).ToListAsync(token);
            if (holder is null || memberships.Count != 1)
                return false;

            var created = await Unclaimed(db, identityId: null, ownerOf: tenantId)
                .FirstOrDefaultAsync(s => s.Id == createdId, token);
            if (created is null || await IsNamedByTenantRowsAsync(db, createdId, token))
                return false;

            var now = Now;
            var moved = memberships[0];
            await db.LockMembershipsAsync([(moved.TenantId, createdId), (moved.TenantId, holderId)], token);
            var held = new NewTenantMember(
                moved.TenantId, holderId, moved.MemberRoles.Select(mr => mr.TenantRoleId).ToList(),
                moved.DirectPermissions?.ToList(), moved.Label, moved.Username, moved.LimitTo24Hours,
                moved.CreatedFromInviteId, MembershipMadeBy.Member, moved.AccessEndsAt)
            {
                How = MembershipJoinHow.Setup,
                By = null,
            };
            await TenantMembershipRepository.StageRemoveAsync(db, moved, MembershipEndHow.System, token);
            await TenantMembershipRepository.StageAddAsync(db, held, token);
            holder.Name = created.Name;
            holder.Username = created.Username;
            var heldRoleIds = db.SubjectRoles.Where(r => r.SubjectId == holderId).Select(r => r.RoleId);
            var passedRoles = await db.SubjectRoles.AsNoTracking()
                .Where(r => r.SubjectId == createdId && !heldRoleIds.Contains(r.RoleId))
                .ToListAsync(token);
            foreach (var role in passedRoles)
            {
                db.SubjectRoles.Add(new SubjectRoleEntity
                {
                    SubjectId = holderId,
                    RoleId = role.RoleId,
                    AssignedAt = now,
                    AssignedById = role.AssignedById,
                });
            }
            await EfFirstPartyTokenRepository.StageRevokeAllForSubjectAsync(db, holderId, adopted, token);
            await db.SaveChangesAsync(token);

            db.Subjects.Remove(created);
            AuthAuditRows.StageSubjectDeleted(db, createdId, actorId: holderId);
            await db.SaveChangesAsync(token);

            return true;
        },
        standsWithoutCheck: moved => !moved,
        isolationLevel: IsolationLevel.Serializable,
        ct: ct);

        // Ends a sign-in the adoption's snapshot missed (MembershipLock). If this fails, the adoption stands,
        // and a retry of setup is refused as already complete and does not come back here.
        if (committed)
            await new EfFirstPartyTokenRepository(Transactional).RevokeAllForSubjectAsync(holderId, adopted, ct);

        return committed;
    }

    /// <summary>The subjects <see cref="ISubjectRepository.AdoptForSetupAsync"/> may adopt for <paramref name="identityId"/>.</summary>
    private static IQueryable<SubjectEntity> AdoptableBySetup(NocturneDbContext db, Guid identityId) =>
        db.Subjects.OfThisServer().Where(s => s.IsActive && !s.IsSystemSubject && !s.IsDemoSubject && !s.IsPlatformAdmin
            && !db.TenantMembers.Any(m => m.SubjectId == s.Id)
            && !db.PasskeyCredentials.Any(c => c.SubjectId == s.Id)
            && !db.TotpCredentials.Any(t => t.SubjectId == s.Id)
            && db.SubjectOidcIdentities.Any(o => o.SubjectId == s.Id && o.Id == identityId)
            && !db.SubjectOidcIdentities.Any(o => o.SubjectId == s.Id && o.Id != identityId));

    /// <inheritdoc/>
    public virtual async Task<Guid?> TakeUnclaimedOidcIdentityAsync(
        Guid identityId, Guid subjectId, string? email, CancellationToken ct, OidcLinkAudit? audit = null)
    {
        await using var db = await Transactional.CreateAsync(ct);
        if (db.HistoryClamped || db.IsShareContext)
            return null;

        return await db.ExecuteInTransactionJudgedByCommitAsync<Guid?>(async token =>
        {
            var identity = await db.SubjectOidcIdentities.AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == identityId && o.SubjectId != subjectId, token);
            if (identity is null)
                return null;

            var holder = await Unclaimed(db, identityId, ownerOf: null)
                .FirstOrDefaultAsync(s => s.Id == identity.SubjectId, token);
            if (holder is null || await IsNamedByTenantRowsAsync(db, holder.Id, token))
                return null;

            db.Subjects.Remove(holder);
            AuthAuditRows.StageSubjectDeleted(db, holder.Id, actorId: subjectId);
            await db.SaveChangesAsync(token);

            var takenId = StageOidcIdentity(
                db,
                new NewSubjectOidcIdentity(
                    subjectId, identity.ProviderId, identity.OidcSubjectId, identity.Issuer, email, Now,
                    UpstreamProvider: identity.UpstreamProvider),
                identity.ClientId,
                audit);
            await db.SaveChangesAsync(token);
            return takenId;
        },
        standsWithoutCheck: taken => taken is null,
        isolationLevel: IsolationLevel.Serializable,
        ct: ct);
    }

    /// <summary>
    /// The subjects that may be deleted because nothing names them but their own global roles, the
    /// provider identity <paramref name="identityId"/> and a membership of tenant
    /// <paramref name="ownerOf"/> (each only when given), as far as the tables without a tenant
    /// show, by the rule <see cref="ISubjectRepository.TakeUnclaimedOidcIdentityAsync"/> states.
    /// With <paramref name="ownerOf"/>, only what the setup owner step writes (<see cref="LeftByOwnerStep"/>).
    /// Every table with a foreign key to <c>subjects</c> is named here or in
    /// <see cref="TenantRowsNaming"/>, and a caller reads both in one transaction, except
    /// <c>tenants.setup_owner_subject_id</c>, which the delete sets to null: a subject that record
    /// names is one the owner step made, and deleting it ends the record; and <c>flag_rules.subject_id</c>,
    /// whose rows only their owner's own sign-in makes and whose strict subject pin hides them from this
    /// unpinned context.
    /// <c>SubjectForeignKeyCoverageTests</c> fails on a foreign key that neither names nor those
    /// exceptions cover. The team tables other than <c>team_tenant_access</c> carry no tenant, so they
    /// are read here.
    /// </summary>
    internal static IQueryable<SubjectEntity> Unclaimed(NocturneDbContext db, Guid? identityId, Guid? ownerOf)
    {
        var otherIdentities = identityId is { } kept
            ? db.SubjectOidcIdentities.Where(o => o.Id != kept)
            : db.SubjectOidcIdentities;

        var unclaimed = NamedByNothing(db, otherIdentities).Where(s => s.IsActive);

        return ownerOf is { } tenantId
            ? LeftByOwnerStep(db, unclaimed, tenantId)
            : unclaimed.Where(s => !db.TenantMembers.Any(m => m.SubjectId == s.Id));
    }

    /// <summary>
    /// The rule <see cref="Unclaimed"/> and <see cref="AbandonedEnrolments"/> share: the ordinary accounts of this
    /// server that have never signed in and that no row without a tenant names but a membership or a global role of
    /// their own, which each of the two judges itself. Of the provider identities, only
    /// <paramref name="refusedIdentities"/> count.
    /// </summary>
    private static IQueryable<SubjectEntity> NamedByNothing(
        NocturneDbContext db, IQueryable<SubjectOidcIdentityEntity> refusedIdentities) =>
        db.Subjects.OfThisServer().Where(s => !s.IsSystemSubject && !s.IsDemoSubject && !s.IsPlatformAdmin
            && s.LastLoginAt == null
            && !refusedIdentities.Any(o => o.SubjectId == s.Id)
            && !db.PasskeyCredentials.Any(c => c.SubjectId == s.Id)
            && !db.TotpCredentials.Any(t => t.SubjectId == s.Id)
            && !db.RecoveryCodes.Any(c => c.SubjectId == s.Id)
            && !db.RefreshTokens.Any(t => t.SubjectId == s.Id)
            && !db.TrustedDevices.Any(d => d.SubjectId == s.Id)
            && !db.TotpStepUpTokens.Any(t => t.SubjectId == s.Id)
            && !db.SubjectAvatars.Any(a => a.SubjectId == s.Id)
            && !db.ChatIdentityDirectory.Any(c => c.NocturneUserId == s.Id)
            && !db.TenantCreationInvites.Any(i => i.CreatedBySubjectId == s.Id)
            && !db.TeamMembers.Any(m => m.SubjectId == s.Id)
            && !db.Teams.Any(t => t.CreatedBySubjectId == s.Id)
            && !db.TeamInvites.Any(i => i.CreatedBySubjectId == s.Id)
            && !db.TeamStaffInvites.Any(i => i.CreatedBySubjectId == s.Id)
            && !db.TeamAccessLinks.Any(l => l.CreatedBySubjectId == s.Id)
            && !db.SubjectRoles.Any(r => r.AssignedById == s.Id));

    /// <summary>
    /// The <paramref name="subjects"/> whose memberships and global roles are what the setup owner
    /// step writes for <paramref name="tenantId"/>: a membership of that tenant holding the owner
    /// role, no membership of any other tenant, and no global role but <see cref="GlobalRoles.Admin"/>.
    /// </summary>
    private static IQueryable<SubjectEntity> LeftByOwnerStep(
        NocturneDbContext db, IQueryable<SubjectEntity> subjects, Guid tenantId) =>
        subjects.Where(s => db.TenantMemberRoles.Any(r => r.TenantMember.SubjectId == s.Id
                && r.TenantMember.TenantId == tenantId && r.TenantRole.Slug == RoleSeeds.Owner)
            && !db.TenantMembers.Any(m => m.SubjectId == s.Id && m.TenantId != tenantId)
            && !db.SubjectRoles.Any(r => r.SubjectId == s.Id && r.Role!.Name != GlobalRoles.Admin));

    /// <summary>
    /// Those of <paramref name="subjectIds"/> that a row of a table that carries a tenant names, in any tenant: of every table
    /// with a foreign key to <c>subjects</c> that <see cref="Unclaimed"/> cannot read, and of the
    /// subject-id columns without one that a single lookup checks. Each tenant's reads run with its id
    /// set local to the transaction, as <see cref="ScrubTenantRowsAsync"/> does; the statements after
    /// them touch no tenant-scoped table.
    /// </summary>
    private static async Task<HashSet<Guid>> NamedByTenantRowsAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> subjectIds, CancellationToken ct)
    {
        var named = new HashSet<Guid>();
        if (subjectIds.Count == 0)
            return named;

        var tenantIds = await db.Tenants.AsNoTracking().Select(t => t.Id).ToListAsync(ct);
        foreach (var tenantId in tenantIds)
        {
            if (db.Database.IsNpgsql())
            {
                await db.Database.ExecuteSqlRawAsync(
                    "SELECT set_config('app.current_tenant_id', {0}, true)", [tenantId.ToString()], ct);
            }

            // Asked of all at once, and of each only where a row names one, which is rare.
            var left = subjectIds.Where(id => !named.Contains(id)).ToList();
            if (!await AnyRowNamesAsync(db, tenantId, left, ct))
                continue;
            foreach (var subjectId in left)
            {
                if (left.Count == 1 || await AnyRowNamesAsync(db, tenantId, [subjectId], ct))
                    named.Add(subjectId);
            }

            if (named.Count == subjectIds.Count)
                break;
        }

        return named;
    }

    private static async Task<bool> IsNamedByTenantRowsAsync(NocturneDbContext db, Guid subjectId, CancellationToken ct) =>
        (await NamedByTenantRowsAsync(db, [subjectId], ct)).Count > 0;

    private static async Task<bool> AnyRowNamesAsync(
        NocturneDbContext db, Guid tenantId, IReadOnlyCollection<Guid> subjectIds, CancellationToken ct)
    {
        foreach (var rows in TenantRowsNaming(db, tenantId, subjectIds))
        {
            if (await rows.AnyAsync(ct))
                return true;
        }

        return false;
    }

    /// <summary>
    /// One query per place a row of tenant <paramref name="tenantId"/> can name one of <paramref name="subjectIds"/>,
    /// each yielding the ids of the rows that do. Lazy, so a caller that stops at the first hit builds
    /// no more.
    /// </summary>
    internal static IEnumerable<IQueryable<Guid>> TenantRowsNaming(NocturneDbContext db, Guid tenantId, IReadOnlyCollection<Guid> subjectIds)
    {
        yield return db.LoginCodes.IgnoreQueryFilters().Where(c => c.TenantId == tenantId && subjectIds.Contains(c.SubjectId)).Select(c => c.Id);
        yield return db.MemberInvites.IgnoreQueryFilters().Where(i => i.TenantId == tenantId && subjectIds.Contains(i.CreatedBySubjectId)).Select(i => i.Id);
        yield return db.OAuthGrants.IgnoreQueryFilters().Where(g => g.TenantId == tenantId && (subjectIds.Contains(g.SubjectId) || subjectIds.Contains(g.CreatedBySubjectId!.Value))).Select(g => g.Id);
        yield return db.OAuthAuthorizationCodes.IgnoreQueryFilters().Where(c => c.TenantId == tenantId && subjectIds.Contains(c.SubjectId)).Select(c => c.Id);
        yield return db.AlertExcursionMutes.IgnoreQueryFilters().Where(m => m.TenantId == tenantId && subjectIds.Contains(m.SubjectId)).Select(m => m.Id);
        yield return db.MembershipRequests.IgnoreQueryFilters().Where(r => r.TenantId == tenantId && (subjectIds.Contains(r.SubjectId) || subjectIds.Contains(r.DecidedBySubjectId!.Value))).Select(r => r.Id);
        yield return db.ClientDevices.IgnoreQueryFilters().Where(d => d.TenantId == tenantId && subjectIds.Contains(d.SubjectId)).Select(d => d.Id);
        yield return db.WidgetPushTokens.IgnoreQueryFilters().Where(t => t.TenantId == tenantId && subjectIds.Contains(t.SubjectId)).Select(t => t.Id);
        yield return db.OAuthDeviceCodes.IgnoreQueryFilters().Where(c => c.TenantId == tenantId && subjectIds.Contains(c.SubjectId!.Value)).Select(c => c.Id);
        yield return db.AlertInvites.IgnoreQueryFilters().Where(i => i.TenantId == tenantId && (subjectIds.Contains(i.CreatedBy) || subjectIds.Contains(i.UsedBy!.Value))).Select(i => i.Id);
        yield return db.AlertExcursionEvents.IgnoreQueryFilters().Where(e => e.TenantId == tenantId && e.ActorKind == AlertActorKind.Member && subjectIds.Contains(e.ActorId!.Value)).Select(e => e.Id);
        yield return db.AlertExcursionReceipts.IgnoreQueryFilters().Where(r => r.TenantId == tenantId && r.ActorKind == AlertActorKind.Member && subjectIds.Contains(r.ActorId)).Select(r => r.Id);
        yield return db.TeamTenantAccess.Where(a => a.TenantId == tenantId && subjectIds.Contains(a.ApprovedBySubjectId!.Value)).Select(a => a.Id);
        yield return db.TeamSiteDeclines.Where(d => d.TeamTenantAccess!.TenantId == tenantId && subjectIds.Contains(d.SubjectId)).Select(d => d.Id);
        yield return db.TeamSiteBlocks.Where(b => b.TenantId == tenantId && (subjectIds.Contains(b.SubjectId) || subjectIds.Contains(b.CreatedBySubjectId!.Value))).Select(b => b.Id);
        yield return db.Goals.IgnoreQueryFilters().Where(g => g.TenantId == tenantId && (subjectIds.Contains(g.ProposedBy!.Value) || subjectIds.Contains(g.AgreedBy!.Value))).Select(g => g.Id);
        yield return db.GoalEvents.IgnoreQueryFilters().Where(e => e.TenantId == tenantId && subjectIds.Contains(e.SubjectId!.Value)).Select(e => e.Id);
        yield return db.WrappedLinks.IgnoreQueryFilters().Where(l => l.TenantId == tenantId && (subjectIds.Contains(l.CreatedBySubjectId) || subjectIds.Contains(l.RevokedBySubjectId!.Value))).Select(l => l.Id);
    }

    /// <inheritdoc/>
    public virtual async Task<int> CountPrimaryAuthFactorsAsync(Guid subjectId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return await CountFactorsAsync(lease.Context, subjectId, except: null, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<FactorRemovalResult> TryRemoveFactorAsync(
        Guid subjectId, SignInFactor factor, CancellationToken ct, Guid? auditTenantId = null)
    {
        // Subject-pinned: ownership is on rows of every tenant, and the factors are on none.
        await using var db = await Pinnable.CreateForSubjectAsync(subjectId, ct);
        return factor switch
        {
            SignInFactor.Passkey { CredentialId: var id } => await RemoveFactorAsync(
                db, subjectId, factor, db.PasskeyCredentials.Where(c => c.Id == id && c.SubjectId == subjectId), auditTenantId, ct),
            SignInFactor.OidcIdentity { IdentityId: var id } => await RemoveFactorAsync(
                db, subjectId, factor, db.SubjectOidcIdentities.Where(i => i.Id == id && i.SubjectId == subjectId), auditTenantId, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(factor)),
        };
    }

    /// <inheritdoc/>
    public virtual async Task<RelayPasskeyStanding> GetRelayPasskeyStandingAsync(Guid subjectId, CancellationToken ct)
    {
        var owner = await OwnsATenantAsync(subjectId, ct);
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        return new RelayPasskeyStanding(
            owner,
            await db.PasskeyCredentials.CountAsync(p => p.SubjectId == subjectId, ct),
            await db.RelayIdentitiesOfCurrentClient().CountAsync(i => i.SubjectId == subjectId, ct),
            await db.WorkingIdentitiesBesideRelay().CountAsync(i => i.SubjectId == subjectId, ct));
    }

    private async Task<bool> OwnsATenantAsync(Guid subjectId, CancellationToken ct)
    {
        await using var memberships = await Pinnable.CreateForSubjectAsync(subjectId, ct);
        return await memberships.TenantMembers.AsNoTracking()
            .Where(m => m.SubjectId == subjectId)
            .Owning()
            .AnyAsync(ct);
    }

    /// <summary>
    /// Whether, without <paramref name="removed"/>, the subject would hold no passkey, no working identity
    /// of another provider and at least one relay identity of the current client
    /// (<see cref="WorkingOidcIdentityFilter.RelayIdentitiesOfCurrentClient"/>):
    /// <see cref="RelayPasskeyStanding.SignsInOnlyThroughRelay"/> after the removal.
    /// </summary>
    private static async Task<bool> LeavesOnlyRelayAsync(NocturneDbContext db, Guid subjectId, SignInFactor removed, CancellationToken ct)
    {
        var passkeys = db.PasskeyCredentials.Where(p => p.SubjectId == subjectId);
        var relay = db.RelayIdentitiesOfCurrentClient().Where(i => i.SubjectId == subjectId);
        var others = db.WorkingIdentitiesBesideRelay().Where(i => i.SubjectId == subjectId);
        switch (removed)
        {
            case SignInFactor.Passkey { CredentialId: var id }:
                passkeys = passkeys.Where(p => p.Id != id);
                break;
            case SignInFactor.OidcIdentity { IdentityId: var id }:
                relay = relay.Where(i => i.Id != id);
                others = others.Where(i => i.Id != id);
                break;
        }

        return !await passkeys.AnyAsync(ct) && !await others.AnyAsync(ct) && await relay.AnyAsync(ct);
    }

    /// <remarks>
    /// Holds the subject's row <c>FOR UPDATE</c> before it reads anything. Two removals for one subject
    /// then run one after the other. An owner grant holds the row <c>FOR KEY SHARE</c> from its relay-only
    /// check to its commit, so it either commits before the ownership read or reads the factors after the
    /// delete. Read committed, not serializable: every read after the lock must see what the lock waited
    /// for, and a serializable snapshot is taken before the wait.
    /// </remarks>
    private static Task<FactorRemovalResult> RemoveFactorAsync<TFactor>(
        NocturneDbContext db, Guid subjectId, SignInFactor factor, IQueryable<TFactor> rows, Guid? auditTenantId, CancellationToken ct)
        where TFactor : class =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await db.LockSubjectRowAsync(subjectId, ct);
            var owner = await db.TenantMembers.AsNoTracking()
                .Where(m => m.SubjectId == subjectId)
                .Owning()
                .AnyAsync(ct);

            if (!await rows.AnyAsync(ct))
                return FactorRemovalResult.NotFound;

            if (await CountFactorsAsync(db, subjectId, factor, ct) < 1)
                return FactorRemovalResult.LastPrimaryFactor;

            if (owner && await LeavesOnlyRelayAsync(db, subjectId, factor, ct))
                return FactorRemovalResult.OwnerPasskeyRequired;

            var providerId = factor is SignInFactor.OidcIdentity { IdentityId: var held }
                ? await db.SubjectOidcIdentities.Where(i => i.Id == held).Select(i => (Guid?)i.ProviderId).FirstOrDefaultAsync(ct)
                : null;

            // Untracked, so a retried attempt never inherits a Deleted entry from the failed one.
            var deleted = await rows.ExecuteDeleteAsync(ct);
            if (deleted > 0)
            {
                switch (factor)
                {
                    case SignInFactor.Passkey { CredentialId: var passkeyId }:
                        CredentialAudit.StagePasskeyRemoved(db, subjectId, passkeyId, auditTenantId);
                        break;
                    case SignInFactor.OidcIdentity { IdentityId: var identityId }:
                        CredentialAudit.StageIdentityUnlinked(db, subjectId, identityId, providerId!.Value, auditTenantId);
                        break;
                }

                await db.SaveChangesAsync(ct);
            }

            await tx.CommitAsync(ct);
            return FactorRemovalResult.Removed;
        });

    /// <summary>
    /// The subject's primary factors, leaving out <paramref name="except"/> when one is being
    /// removed: passkeys, and OIDC identities whose provider can sign in
    /// (<see cref="WorkingOidcIdentityFilter"/>).
    /// </summary>
    private static async Task<int> CountFactorsAsync(NocturneDbContext db, Guid subjectId, SignInFactor? except, CancellationToken ct)
    {
        var passkeys = db.PasskeyCredentials.Where(p => p.SubjectId == subjectId);
        var identities = db.WorkingOidcIdentities().Where(i => i.SubjectId == subjectId);
        switch (except)
        {
            case SignInFactor.Passkey { CredentialId: var id }:
                passkeys = passkeys.Where(p => p.Id != id);
                break;
            case SignInFactor.OidcIdentity { IdentityId: var id }:
                identities = identities.Where(i => i.Id != id);
                break;
        }

        return await passkeys.CountAsync(ct) + await identities.CountAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<int> CountStrandedByProviderAsync(Guid providerId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        return await db.Subjects
            .Where(s => db.WorkingOidcIdentities().Any(i => i.SubjectId == s.Id && i.ProviderId == providerId)
                || db.RelayIdentitiesOfCurrentClient().Any(i => i.SubjectId == s.Id && i.ProviderId == providerId))
            .WhoCannotSignIn(db, _linkRoute, withoutProvider: providerId)
            .CountAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<string?>> ListWorkingRelayUpstreamsAsync(CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return await lease.Context.WorkingRelayIdentities().Select(i => i.UpstreamProvider).Distinct().ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<int> CountLeftOnRelayByProviderAsync(Guid providerId, CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        var db = lease.Context;
        var others = db.WorkingIdentitiesBesideRelay().Where(i => i.ProviderId != providerId);
        return await db.Subjects
            .Where(s => db.WorkingOidcIdentities().Any(i => i.SubjectId == s.Id && i.ProviderId == providerId)
                && !db.PasskeyCredentials.Any(p => p.SubjectId == s.Id)
                && !others.Any(i => i.SubjectId == s.Id)
                && db.WorkingRelayIdentities().Any(i => i.SubjectId == s.Id && i.ProviderId != providerId))
            .CountAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> TenantHasCredentialedMemberAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await Pinnable.CreateSystemPinnedAsync(tenantId, ct);
        return await db.TenantMembers.AsNoTracking()
            .Where(m => m.TenantId == tenantId)
            .WhoHoldSetupCredentials(db)
            .AnyAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<DateTime?> LastModifiedAsync(CancellationToken ct)
    {
        await using var lease = await OpenAsync(ct);
        return await lease.Context.Subjects.AsNoTracking()
            .OrderByDescending(s => s.UpdatedAt)
            .Select(s => (DateTime?)s.UpdatedAt)
            .FirstOrDefaultAsync(ct);
    }

    private static SubjectRecord? ToRecord(SubjectEntity? subject) =>
        subject is null ? null : SubjectMapper.ToRecord(
            subject,
            subject.SubjectRoles.Where(sr => sr.Role is not null).Select(sr => RoleMapper.ToDomainModel(sr.Role!)).ToList());

    private static SubjectOidcIdentity ToIdentity(SubjectOidcIdentityEntity identity) => new()
    {
        Id = identity.Id,
        SubjectId = identity.SubjectId,
        ProviderId = identity.ProviderId,
        ProviderName = identity.Provider?.Name ?? "Unknown",
        ProviderIcon = identity.Provider?.Icon,
        ProviderButtonColor = identity.Provider?.ButtonColor,
        OidcSubjectId = identity.OidcSubjectId,
        Issuer = identity.Issuer,
        Email = identity.Email,
        AccountName = identity.LoginName is null && identity.DisplayName is null
            ? null
            : new OidcAccountName(identity.LoginName, identity.DisplayName),
        LinkedAt = identity.LinkedAt,
        LastUsedAt = identity.LastUsedAt,
        IsNocturneRelay = identity.Provider?.ProviderType == OidcProvider.NocturneRelayType,
        UpstreamProvider = identity.UpstreamProvider,
        IsWorking = WorkingOidcIdentityFilter.Works(identity),
        NeedsRelink = identity.Provider is { ProviderType: OidcProvider.NocturneRelayType } relay && relay.ClientId != identity.ClientId,
    };
}
