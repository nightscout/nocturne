using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Events;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using V4Models = Nocturne.Core.Models.V4;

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
/// nothing. Temp basals are left out: they are not part of a meal, and theirs is a large table with no index on the
/// correlation id. Notes have none either, but are read only when a stored record is sent with another id.
/// </remarks>
internal static class TreatmentGroups
{
    /// <summary>The group <paramref name="From"/> that a record of <paramref name="Source"/> left for <paramref name="To"/>.</summary>
    internal readonly record struct Move(Guid From, Guid To, string? Source);

    private static readonly Dictionary<Type, (Type Record, Mover MoveAsync)> Tables = new()
    {
        [typeof(BolusEntity)] = (typeof(V4Models.Bolus), MoveAsync<BolusEntity>),
        [typeof(CarbIntakeEntity)] = (typeof(V4Models.CarbIntake), MoveAsync<CarbIntakeEntity>),
        [typeof(BolusCalculationEntity)] = (typeof(V4Models.BolusCalculation), MoveAsync<BolusCalculationEntity>),
        [typeof(BGCheckEntity)] = (typeof(V4Models.BGCheck), MoveAsync<BGCheckEntity>),
        [typeof(NoteEntity)] = (typeof(V4Models.Note), MoveAsync<NoteEntity>),
        [typeof(DeviceEventEntity)] = (typeof(V4Models.DeviceEvent), MoveAsync<DeviceEventEntity>),
        [typeof(BasalInjectionEntity)] = (typeof(V4Models.BasalInjection), MoveAsync<BasalInjectionEntity>),
    };

    private delegate Task<List<RegroupedRecord>> Mover(NocturneDbContext ctx, IReadOnlyDictionary<Guid, Move> byGroup, CancellationToken ct);

    /// <summary>Whether <typeparamref name="T"/> is a record that is grouped so.</summary>
    internal static bool Holds<T>() => Tables.ContainsKey(typeof(T));

    /// <summary>
    /// The groups the tracked, not yet saved <paramref name="written"/> leave. A Note leaves alone: a member can give one
    /// to a dose, and a note that goes to another dose must not take the first with it.
    /// </summary>
    internal static List<Move> LeftBy<T>(NocturneDbContext ctx, IEnumerable<T> written) where T : class, IV4TimeSeriesEntity =>
        !Holds<T>() || typeof(T) == typeof(NoteEntity)
            ? []
            :
            [
                .. written
                    .Select(e => (Stored: ctx.Entry(e).Property(x => x.CorrelationId).OriginalValue, Row: e))
                    .Where(w => w.Stored is { } stored && stored != Guid.Empty
                        && w.Row.CorrelationId is { } sent && sent != Guid.Empty && sent != stored)
                    .Select(w => new Move(w.Stored!.Value, w.Row.CorrelationId!.Value, w.Row.DataSource)),
            ];

    /// <summary>Those of the tracked, not yet saved <paramref name="written"/> that change their correlation id.</summary>
    internal static List<RegroupedRecord> MovedAmong<T>(NocturneDbContext ctx, IEnumerable<T> written) where T : class, IV4TimeSeriesEntity =>
        !Tables.TryGetValue(typeof(T), out var table)
            ? []
            :
            [
                .. written
                    .Select(e => (From: ctx.Entry(e).Property(x => x.CorrelationId).OriginalValue, Row: e))
                    .Where(w => w.From != w.Row.CorrelationId)
                    .Select(w => new RegroupedRecord(table.Record, w.Row.Id, w.From, w.Row.Timestamp)),
            ];

    /// <summary>
    /// Moves the other members of each group left, in the caller's transaction. A group that two records left
    /// follows the first of them. A member the history clamp hides from the writer moves too, and none is answered.
    /// </summary>
    /// <returns>The members moved, for the caller to publish once it has committed.</returns>
    internal static async Task<IReadOnlyList<RegroupedRecord>> MoveAsync(NocturneDbContext ctx, IReadOnlyCollection<Move> left, CancellationToken ct)
    {
        if (left.Count == 0)
            return [];

        var byGroup = left.DistinctBy(move => move.From).ToDictionary(move => move.From);
        await ctx.PlanForEachArrayAsync(byGroup.Count, ct);
        return await ctx.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                List<RegroupedRecord> moved = [];
                foreach (var (_, moveAsync) in Tables.Values)
                    moved.AddRange(await moveAsync(ctx, byGroup, token));
                if (moved.Count > 0)
                    await ctx.SaveChangesAsync(token);
                return moved;
            },
            ct);
    }

    private static async Task<List<RegroupedRecord>> MoveAsync<T>(
        NocturneDbContext ctx, IReadOnlyDictionary<Guid, Move> byGroup, CancellationToken ct)
        where T : class, IV4TimeSeriesEntity
    {
        var record = Tables[typeof(T)].Record;
        List<RegroupedRecord> moved = [];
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
                moved.Add(new RegroupedRecord(record, member.Id, group, member.Timestamp));
            }
        }

        return moved;
    }
}
