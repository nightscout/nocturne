using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// The legacy-id lookups of <see cref="ILegacyKeyedRepository{TRecord}"/> a pull resolves a
/// written-back copy through, over the state spans of <paramref name="categories"/>: those a legacy
/// treatment is stored as, and read back and written back as.
/// </summary>
public sealed class StateSpanLegacyKeys(INocturneDbContextFactory contexts, IReadOnlyCollection<string> categories)
{
    private readonly List<string> _categories = [.. categories];

    private IQueryable<StateSpanEntity> Rows(NocturneDbContext db) =>
        db.StateSpans.IncludingDeleted().AsNoTracking().Where(s => _categories.Contains(s.Category));

    /// <summary>The ids a re-upload would find held, by a live span or by one the user deleted.</summary>
    /// <remarks>
    /// Reads with the history clamp lifted, as <see cref="V4RepositoryBase{TModel,TEntity}.GetHeldLegacyIdsAsync"/> does.
    /// </remarks>
    public async Task<HeldLegacyIds> GetHeldLegacyIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct)
    {
        if (legacyIds.Count == 0)
            return RecreationBlocks<string>.None.ToHeldLegacyIds();

        await using var db = await contexts.CreateAsync(ct);
        var ids = LegacyIdCase.LookupForms(legacyIds);
        var held = await db.WriteWithHistoryClampLiftedAsync(
            token => Rows(db)
                .Where(s => s.LegacyId != null && ids.Contains(s.LegacyId))
                .WhereBlocksSpanRecreation()
                .Select(s => new { Key = s.LegacyId!, Live = s.DeletedAt == null })
                .ToListAsync(token),
            ct);
        var blocks = await db.HeldKeysAsync<StateSpanEntity>(RecreationBlockKind.LegacyId, ids, ct);
        return RecreationBlocks<string>.From([.. held.Select(s => (s.Key, s.Live)), .. blocks.Select(key => (key, false))])
            .ToHeldLegacyIds();
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetLegacyIdsWriteBackMaySendAsync" />
    public async Task<IEnumerable<WriteBackSendable>> GetLegacyIdsWriteBackMaySendAsync(
        IReadOnlyCollection<string> legacyIds, string skippedSource, CancellationToken ct)
    {
        if (legacyIds.Count == 0)
            return [];

        await using var db = await contexts.CreateAsync(ct);
        return await WriteBackMaySendAsync(Rows(db), legacyIds, skippedSource, ct);
    }

    /// <summary><see cref="GetLegacyIdsWriteBackMaySendAsync"/> over <paramref name="spans"/>, deleted ones included.</summary>
    internal static async Task<IEnumerable<WriteBackSendable>> WriteBackMaySendAsync(
        IQueryable<StateSpanEntity> spans, IReadOnlyCollection<string> legacyIds, string skippedSource, CancellationToken ct)
    {
        var ids = LegacyIdCase.LookupForms(legacyIds);
        var rows = await spans
            .Where(s => s.LegacyId != null && ids.Contains(s.LegacyId))
            .WhereBlocksSpanRecreation()
            .Select(s => new LegacyWireIdLookups.WriteBackCandidate(s.LegacyId!, s.Id, s.Source, s.DeletedAt, s.WrittenLive, s.WriteBackSentFingerprint, s.StartTimestamp))
            .ToListAsync(ct);
        var swept = await spans
            .Where(s => s.DeletedAt != null && s.LegacyId != null && ids.Contains(s.LegacyId) && s.Source != skippedSource
                && s.WriteBackSentFingerprint != null && !EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty))
            .WhereCategoryIsCurrent()
            .Select(s => new LegacyWireIdLookups.WriteBackCandidate(s.LegacyId!, s.Id, s.Source, s.DeletedAt, s.WrittenLive, s.WriteBackSentFingerprint, s.StartTimestamp))
            .ToListAsync(ct);
        return
        [
            .. LegacyWireIdLookups.WriteBackMaySend(rows, skippedSource).Select(r => r.Sendable),
            .. LegacyWireIdLookups.Swept(swept, rows),
        ];
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.ResolveUuidLegacyIdsAsync" />
    public async Task<IEnumerable<WireLegacyId>> ResolveUuidLegacyIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await LegacyWireIdLookups.ResolveUuidLegacyIdsAsync(Rows(db), ids, ct);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.ResolveHashedLegacyIdsAsync" />
    /// <remarks>A span is timed by its start, which its treatment's <c>created_at</c> carries.</remarks>
    public async Task<IEnumerable<WireLegacyId>> ResolveHashedLegacyIdsAsync(
        IReadOnlyCollection<string> ids, DateTime from, DateTime to, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await LegacyWireIdLookups.ResolveHashedLegacyIdsAsync(
            Rows(db), s => s.StartTimestamp >= from && s.StartTimestamp <= to, ids, ct);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.ResolveKeyedOwnIdsAsync" />
    public async Task<IEnumerable<WireLegacyId>> ResolveKeyedOwnIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await LegacyWireIdLookups.ResolveKeyedOwnIdsAsync(Rows(db), ids, ct);
    }
}
