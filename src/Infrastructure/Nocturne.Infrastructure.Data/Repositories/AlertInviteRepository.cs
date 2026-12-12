using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IAlertInviteRepository"/> over <see cref="NocturneDbContext"/>, one context per call, and
/// the one place that writes <c>alert_invites</c>. Constructed over a caller's <see cref="DbUnitOfWork"/>
/// it also serves the stop of what a member made: <see cref="StageRevokeLiveMadeByAsync"/> and
/// <see cref="CapLiveMadeByAsync"/>, which <see cref="MemberCreations"/> and <c>MadeByStop</c> call.
/// </summary>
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
    /// and has pinned to the tenant, and stages without saving.
    /// </summary>
    public AlertInviteRepository(DbUnitOfWork unit)
    {
        _unit = unit ?? throw new ArgumentNullException(nameof(unit));
    }

    private INocturneDbContextFactory Standalone => _contexts ?? throw new InvalidOperationException(
        "A repository over a unit of work serves only the stop of a maker's invites.");

    private NocturneDbContext OnUnit => _unit?.Context ?? throw new InvalidOperationException(
        "The stop of a maker's invites stages on the caller's unit of work.");

    /// <inheritdoc/>
    public async Task<AlertInviteRecord> CreateAsync(NewAlertInvite invite, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        var entity = new AlertInviteEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = db.TenantId,
            CreatedBy = invite.CreatedBy,
            Token = NewToken(),
            AlertRuleChannelId = invite.AlertRuleChannelId,
            PermissionScope = invite.PermissionScope,
            IsUsed = false,
            ExpiresAt = invite.Now + IAlertInviteRepository.Lifetime,
            CreatedAt = invite.Now,
        };
        db.AlertInvites.Add(entity);
        await db.SaveChangesAsync(ct);
        return ToRecord(entity);
    }

    /// <inheritdoc/>
    public async Task<AlertInviteRecord?> FindByTokenAsync(string token, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        var entity = await db.AlertInvites.AsNoTracking().FirstOrDefaultAsync(i => i.Token == token, ct);
        return entity is null ? null : ToRecord(entity);
    }

    /// <inheritdoc/>
    public async Task<AlertInviteRedemption> RedeemAsync(string token, Guid? subjectId, DateTime now, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        var invite = await db.AlertInvites.FirstOrDefaultAsync(i => i.Token == token, ct);
        if (invite is null)
            return AlertInviteRedemption.NotFound;
        if (invite.IsUsed)
            return AlertInviteRedemption.AlreadyRedeemed;
        if (invite.ExpiresAt < now)
            return AlertInviteRedemption.Expired;
        if (subjectId is not { } by)
            return AlertInviteRedemption.NoSubject;

        invite.IsUsed = true;
        invite.UsedBy = by;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return AlertInviteRedemption.NotFound;
        }

        return AlertInviteRedemption.Redeemed;
    }

    /// <inheritdoc/>
    public async Task<AlertInviteRevocation> RevokeAsync(Guid id, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        var invite = await db.AlertInvites.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (invite is null)
            return AlertInviteRevocation.NotFound;
        if (invite.IsUsed)
            return AlertInviteRevocation.AlreadyRedeemed;

        db.AlertInvites.Remove(invite);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return AlertInviteRevocation.NotFound;
        }

        return AlertInviteRevocation.Revoked;
    }

    /// <summary>
    /// Stages on the unit, without saving, the deletion of every alert invite <paramref name="subjectId"/> made
    /// on the pinned tenant that has not been redeemed or expired at <paramref name="now"/>. A redeemed invite
    /// has done its work, so it stays.
    /// </summary>
    /// <returns>The ids it staged, for <see cref="UnstageRevokeLiveMadeBy"/> when the removal is refused.</returns>
    public async Task<IReadOnlyList<Guid>> StageRevokeLiveMadeByAsync(Guid subjectId, DateTime now, CancellationToken ct)
    {
        var db = OnUnit;
        var tenantId = db.TenantId;
        var live = await db.AlertInvites
            .Where(i => i.TenantId == tenantId && i.CreatedBy == subjectId && !i.IsUsed && i.ExpiresAt > now)
            .ToListAsync(ct);
        db.AlertInvites.RemoveRange(live);
        return live.Select(i => i.Id).ToList();
    }

    /// <summary>Takes back what <see cref="StageRevokeLiveMadeByAsync"/> staged.</summary>
    public void UnstageRevokeLiveMadeBy(IReadOnlyCollection<Guid> inviteIds)
    {
        var db = OnUnit;
        foreach (var entry in db.ChangeTracker.Entries<AlertInviteEntity>()
                     .Where(e => inviteIds.Contains(e.Entity.Id)).ToList())
            entry.State = EntityState.Detached;
    }

    /// <summary>
    /// Lowers to <paramref name="end"/> the expiry of each alert invite <paramref name="subjectId"/> made that
    /// has not been redeemed and expires later. An invite whose deletion is already staged is left alone.
    /// </summary>
    public async Task CapLiveMadeByAsync(Guid subjectId, DateTime end, CancellationToken ct)
    {
        var db = OnUnit;
        var tenantId = db.TenantId;
        var invites = await db.AlertInvites
            .Where(i => i.TenantId == tenantId && i.CreatedBy == subjectId && !i.IsUsed && i.ExpiresAt > end)
            .ToListAsync(ct);
        foreach (var invite in invites.Where(i => db.Entry(i).State != EntityState.Deleted))
            invite.ExpiresAt = end;
    }

    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .Replace("+", "-")
        .Replace("/", "_")
        .TrimEnd('=');

    private static AlertInviteRecord ToRecord(AlertInviteEntity e) =>
        new(e.Id, e.Token, e.AlertRuleChannelId, e.PermissionScope, e.IsUsed, e.ExpiresAt, e.CreatedAt);
}
