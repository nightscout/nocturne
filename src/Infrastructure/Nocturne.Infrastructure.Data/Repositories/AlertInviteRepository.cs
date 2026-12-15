using System.Linq.Expressions;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IAlertInviteRepository"/> over <see cref="NocturneDbContext"/>, one context per call, and
/// the one place that writes <c>alert_invites</c>. Constructed over a caller's <see cref="DbUnitOfWork"/>
/// it also serves the stop of what a member made: <see cref="DeleteLiveMadeByAsync"/> and
/// <see cref="CapLiveMadeByAsync"/>, which <c>MadeByStop</c> and <see cref="MemberCreations"/> call.
/// </summary>
/// <remarks>
/// Every write after the insert is one statement whose predicate is the state it needs (unredeemed,
/// unexpired, a maker in force), so the row's lock, not an earlier read, decides between a redeem, a
/// revoke and a stop that race, and a write that finds its row already gone touches nothing.
/// </remarks>
public class AlertInviteRepository : IAlertInviteRepository
{
    private readonly INocturneDbContextFactory? _contexts;
    private readonly DbUnitOfWork? _unit;

    /// <summary>A repository whose calls each open their own context and save what they write.</summary>
    public AlertInviteRepository(INocturneDbContextFactory contexts)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
    }

    /// <summary>
    /// A repository whose stop of a maker's invites runs on <paramref name="unit"/>, which the caller owns
    /// and has pinned to the tenant, inside the work of <see cref="DbUnitOfWork.CommitAsync{T}"/>, whose
    /// transaction then holds its statements.
    /// </summary>
    public AlertInviteRepository(DbUnitOfWork unit)
    {
        _unit = unit ?? throw new ArgumentNullException(nameof(unit));
    }

    private INocturneDbContextFactory Standalone => _contexts ?? throw new InvalidOperationException(
        "A repository over a unit of work serves only the stop of a maker's invites.");

    private NocturneDbContext OnUnit => _unit?.Context ?? throw new InvalidOperationException(
        "The stop of a maker's invites runs on the caller's unit of work.");

    /// <inheritdoc/>
    /// <remarks>
    /// Holds the maker's subject row, then their membership lock, in the order <see cref="MembershipLock"/> states, from
    /// the check to the commit, so a removal or a lowered end commits first and is read here, or waits and stops this invite.
    /// </remarks>
    public async Task<AlertInviteRecord?> CreateAsync(NewAlertInvite invite, CancellationToken ct)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(Standalone, ct);
        var db = unit.Context;
        var stored = await unit.CommitAsync<AlertInviteEntity?>(
            async token =>
            {
                await db.LockSubjectRowSharedAsync(invite.CreatedBy, token);
                await db.LockMembershipAsync(db.TenantId, invite.CreatedBy, token);
                if (!await IsMemberInForceAsync(db, invite.CreatedBy, invite.Now, token))
                    return null;

                var entity = new AlertInviteEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = db.TenantId,
                    CreatedBy = invite.CreatedBy,
                    Token = NewToken(),
                    AlertRuleChannelId = invite.AlertRuleChannelId,
                    PermissionScope = invite.PermissionScope,
                    IsUsed = false,
                    ExpiresAt = TimeBounds.Earlier(
                        invite.Now + IAlertInviteRepository.Lifetime, await AccessEndOfAsync(db, invite.CreatedBy, token)),
                    CreatedAt = invite.Now,
                };
                db.AlertInvites.Add(entity);
                await db.SaveChangesAsync(token);
                return entity;
            },
            verifySucceeded: (entity, token) =>
                entity is null ? Task.FromResult(false) : db.AlertInvites.AnyAsync(i => i.Id == entity.Id, token),
            ct: ct);
        return stored is null ? null : ToRecord(stored);
    }

    /// <inheritdoc/>
    public async Task<AlertInviteValidity> ValidateAsync(string token, DateTime now, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        var (invite, refusal) = await JudgeAsync(db, i => i.Token == token, now, ct);
        return new AlertInviteValidity(invite is null ? null : ToRecord(invite), refusal);
    }

    /// <inheritdoc/>
    public async Task<AlertInviteRedemption> RedeemAsync(string token, Guid? subjectId, DateTime now, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        var (invite, refusal) = await JudgeAsync(db, i => i.Token == token, now, ct);
        if (refusal is { } refused)
            return refused;
        if (subjectId is not { } by)
            return AlertInviteRedemption.NoSubject;

        var id = invite!.Id;
        var claimed = await db.AlertInvites
            .Where(i => i.Id == id && !i.IsUsed && i.ExpiresAt >= now)
            .Where(MadeByMemberInForce(db, now))
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.IsUsed, true).SetProperty(i => i.UsedBy, by), ct);
        if (claimed == 1)
            return AlertInviteRedemption.Redeemed;

        return (await JudgeAsync(db, i => i.Id == id, now, ct)).Refusal ?? AlertInviteRedemption.Expired;
    }

    /// <inheritdoc/>
    public async Task<AlertInviteRevocation> RevokeAsync(Guid id, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        if (await db.AlertInvites.Where(i => i.Id == id && !i.IsUsed).ExecuteDeleteAsync(ct) == 1)
            return AlertInviteRevocation.Revoked;

        return await db.AlertInvites.AnyAsync(i => i.Id == id, ct)
            ? AlertInviteRevocation.AlreadyRedeemed
            : AlertInviteRevocation.NotFound;
    }

    /// <summary>
    /// Deletes at once, on the unit's transaction, every alert invite <paramref name="subjectId"/> made on the
    /// pinned tenant that is unredeemed and unexpired at <paramref name="now"/> when the statement runs. A
    /// redeemed invite has done its work, so it stays, whenever its redeem committed.
    /// </summary>
    public async Task DeleteLiveMadeByAsync(Guid subjectId, DateTime now, CancellationToken ct)
    {
        var db = OnUnit;
        var tenantId = db.TenantId;
        await db.AlertInvites
            .Where(i => i.TenantId == tenantId && i.CreatedBy == subjectId && !i.IsUsed && i.ExpiresAt > now)
            .ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Lowers to <paramref name="end"/>, at once on the unit's transaction, the expiry of each alert invite
    /// <paramref name="subjectId"/> made that is unredeemed and expires later when the statement runs.
    /// </summary>
    public async Task CapLiveMadeByAsync(Guid subjectId, DateTime end, CancellationToken ct)
    {
        var db = OnUnit;
        var tenantId = db.TenantId;
        await db.AlertInvites
            .Where(i => i.TenantId == tenantId && i.CreatedBy == subjectId && !i.IsUsed && i.ExpiresAt > end)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.ExpiresAt, end), ct);
    }

    private static Expression<Func<AlertInviteEntity, bool>> MadeByMemberInForce(NocturneDbContext db, DateTime now) =>
        MembershipLiveness.MadeByMemberInForce<AlertInviteEntity>(db.TenantMembers, now, i => i.TenantId, i => i.CreatedBy);

    private static Task<bool> IsMemberInForceAsync(NocturneDbContext db, Guid subjectId, DateTime now, CancellationToken ct) =>
        db.TenantMembers.IsMemberInForceAsync(db.TenantId, subjectId, now, ct);

    private static Task<DateTime?> AccessEndOfAsync(NocturneDbContext db, Guid subjectId, CancellationToken ct)
    {
        var tenantId = db.TenantId;
        return db.TenantMembers.Where(m => m.TenantId == tenantId && m.SubjectId == subjectId).Select(m => m.AccessEndsAt).SingleAsync(ct);
    }

    /// <summary>
    /// The invite <paramref name="which"/> names and what a redeem at <paramref name="now"/> would refuse it
    /// for, by the predicate the claim in <see cref="RedeemAsync"/> writes under.
    /// </summary>
    private static async Task<(AlertInviteEntity? Invite, AlertInviteRedemption? Refusal)> JudgeAsync(
        NocturneDbContext db, Expression<Func<AlertInviteEntity, bool>> which, DateTime now, CancellationToken ct)
    {
        var madeInForce = db.AlertInvites.Where(MadeByMemberInForce(db, now));
        var found = await db.AlertInvites.AsNoTracking().Where(which)
            .Select(i => new { Invite = i, MakerInForce = madeInForce.Any(m => m.Id == i.Id) })
            .FirstOrDefaultAsync(ct);
        return (found?.Invite, found switch
        {
            null => AlertInviteRedemption.NotFound,
            { Invite.IsUsed: true } => AlertInviteRedemption.AlreadyRedeemed,
            _ when found.Invite.ExpiresAt < now || !found.MakerInForce => AlertInviteRedemption.Expired,
            _ => null,
        });
    }

    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .Replace("+", "-")
        .Replace("/", "_")
        .TrimEnd('=');

    private static AlertInviteRecord ToRecord(AlertInviteEntity e) =>
        new(e.Id, e.Token, e.AlertRuleChannelId, e.PermissionScope, e.IsUsed, e.ExpiresAt, e.CreatedAt);
}
