using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Moves a group of treatment records, those that share one correlation id, to the id a source sends for the
/// record it stored in that group. The carbs a person added to a connector's bolus are in the bolus's group and
/// the source does not know them, so without the move a source that names the bolus's group by another id would
/// leave them behind, and the meal would be served as two treatments.
/// </summary>
/// <remarks>
/// The source's own records stay where they are, because it names the group of each itself: two of them that it
/// now sends apart are apart. A record that comes with no correlation id says nothing of its group and moves
/// nothing.
/// </remarks>
internal static class TreatmentGroups
{
    /// <summary>The group <paramref name="From"/> that a record of <paramref name="Source"/> left for <paramref name="To"/>.</summary>
    internal readonly record struct Move(Guid From, Guid To, string? Source);

    private static readonly Dictionary<Type, Func<NocturneDbContext, IReadOnlyDictionary<Guid, Move>, CancellationToken, Task<bool>>> Tables = new()
    {
        [typeof(BolusEntity)] = Moves<BolusEntity>(),
        [typeof(CarbIntakeEntity)] = Moves<CarbIntakeEntity>(),
        [typeof(BolusCalculationEntity)] = Moves<BolusCalculationEntity>(),
        [typeof(BGCheckEntity)] = Moves<BGCheckEntity>(),
        [typeof(NoteEntity)] = Moves<NoteEntity>(),
        [typeof(DeviceEventEntity)] = Moves<DeviceEventEntity>(),
        [typeof(TempBasalEntity)] = Moves<TempBasalEntity>(),
        [typeof(BasalInjectionEntity)] = Moves<BasalInjectionEntity>(),
    };

    /// <summary>Whether <typeparamref name="T"/> is a record that is grouped so.</summary>
    internal static bool Holds<T>() => Tables.ContainsKey(typeof(T));

    /// <summary>The groups the tracked, not yet saved <paramref name="written"/> leave.</summary>
    internal static List<Move> LeftBy<T>(NocturneDbContext ctx, IEnumerable<T> written) where T : class, IV4TimeSeriesEntity =>
        !Holds<T>()
            ? []
            :
            [
                .. written
                    .Select(e => (Stored: ctx.Entry(e).Property(x => x.CorrelationId).OriginalValue, Row: e))
                    .Where(w => w.Stored is { } stored && stored != Guid.Empty
                        && w.Row.CorrelationId is { } sent && sent != Guid.Empty && sent != stored)
                    .Select(w => new Move(w.Stored!.Value, w.Row.CorrelationId!.Value, w.Row.DataSource)),
            ];

    /// <summary>
    /// Moves the other members of each group left, in the caller's transaction. A group that two records left
    /// follows the first of them. A member the history clamp hides from the writer moves too, and none is answered.
    /// </summary>
    internal static async Task MoveAsync(NocturneDbContext ctx, IReadOnlyCollection<Move> left, CancellationToken ct)
    {
        if (left.Count == 0)
            return;

        var byGroup = left.DistinctBy(move => move.From).ToDictionary(move => move.From);
        await ctx.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                var moved = false;
                foreach (var table in Tables.Values)
                    moved |= await table(ctx, byGroup, token);
                return moved ? await ctx.SaveChangesAsync(token) : 0;
            },
            ct);
    }

    private static Func<NocturneDbContext, IReadOnlyDictionary<Guid, Move>, CancellationToken, Task<bool>> Moves<T>()
        where T : class, IV4TimeSeriesEntity =>
        async (ctx, byGroup, ct) =>
        {
            var moved = false;
            foreach (var groups in byGroup.Keys.Chunk(1000))
            {
                var members = await ctx.Set<T>()
                    .Where(e => e.CorrelationId != null && groups.Contains(e.CorrelationId.Value))
                    .ToListAsync(ct);
                foreach (var member in members)
                {
                    // A member the write has tracked and saved can carry another id than the one the query matched.
                    if (member.CorrelationId is not { } group || !byGroup.TryGetValue(group, out var move)
                        || (member.DataSource is { } source && source == move.Source))
                        continue;

                    member.CorrelationId = move.To;
                    moved = true;
                }
            }

            return moved;
        };
}
