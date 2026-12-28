using Moq;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.TestDoubles;

internal static class StateSpanServiceMockExtensions
{
    /// <summary>
    /// Backs the reads and writes the device status decomposer makes with <paramref name="rows"/>, as
    /// the store would: a span's id is its original id when it has one, every read is a copy, and an
    /// original id in <paramref name="deleted"/> is held by a row the user deleted, which no read sees
    /// and which blocks an upsert. A write ends and releases the stored spans as the store does, by the
    /// decisions of <see cref="StateSpanSuccession"/>.
    /// </summary>
    public static List<StateSpan> BacksWith(
        this Mock<IStateSpanService> mock, List<StateSpan> rows, ISet<string>? deleted = null)
    {
        mock
            .Setup(s => s.GetStateSpansAroundAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<IReadOnlyCollection<string?>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(Around);
        mock
            .Setup(s => s.GetStateSpansAroundPastClampAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<IReadOnlyCollection<string?>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(Around);
        mock
            .Setup(s => s.GetStateSpansKeyedOrEndingAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyCollection<DateTime>>(), It.IsAny<IReadOnlyCollection<DateTime>>(), It.IsAny<CancellationToken>()))
            .Returns(KeyedOrEnding);
        mock
            .Setup(s => s.GetStateSpansKeyedOrEndingPastClampAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyCollection<DateTime>>(), It.IsAny<IReadOnlyCollection<DateTime>>(), It.IsAny<CancellationToken>()))
            .Returns(KeyedOrEnding);
        mock
            .Setup(s => s.UpsertStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<StateSpan> spans, WriteOrigin _, CancellationToken _) => Upsert(rows, deleted, spans));
        mock
            .Setup(s => s.UpdateStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<StateSpan> spans, WriteOrigin _, CancellationToken _) => Update(rows, spans));
        mock
            .Setup(s => s.WriteRefoldedPumpModeSpansAsync(
                It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(),
                It.IsAny<PumpFoldSpans>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<StateSpan> changed, IReadOnlyList<StateSpan> opened, WriteOrigin _, PumpFoldSpans _, CancellationToken _) =>
            {
                Update(rows, changed);
                Upsert(rows, deleted, opened);
                return Task.CompletedTask;
            });
        mock
            .Setup(s => s.GetDeletedPumpSuspensionsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                keys.Where(k => deleted?.Contains(k) == true).ToHashSet());
        mock
            .Setup(s => s.GetDeletedOverridesAsync(
                It.IsAny<IReadOnlyCollection<string?>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return rows;

        Task<IReadOnlyList<StateSpan>> Around(
            StateSpanCategory category, DateTime from, DateTime through, IReadOnlyCollection<string?> sources,
            int following, CancellationToken ct)
        {
            var inCategory = rows.Where(s => s.Category == category).ToList();
            var around = inCategory
                .Where(s => s.EndTimestamp == null || (s.EndTimestamp >= from && s.StartTimestamp <= through))
                .Concat(sources.Select(source => string.IsNullOrEmpty(source) ? null : source).Distinct()
                    .SelectMany(source => inCategory
                        .Where(s => s.StartTimestamp > through && (source is null || s.Source == source))
                        .OrderBy(s => s.StartTimestamp)
                        .Take(following)));
            return Task.FromResult<IReadOnlyList<StateSpan>>([.. around.Distinct().Select(Copy)]);
        }

        Task<IReadOnlyList<StateSpan>> KeyedOrEnding(
            StateSpanCategory category, IReadOnlyCollection<string> originalIds, IReadOnlyCollection<DateTime> endingAt,
            IReadOnlyCollection<DateTime> firstSuspensionAfter, CancellationToken ct)
        {
            var (entities, rowsById) = Mapped(rows);
            return Task.FromResult<IReadOnlyList<StateSpan>>([.. StateSpanRepository.KeyedOrEnding(
                    [.. entities.Values.Where(e => e.Category == category.ToString())], entities, originalIds, endingAt,
                    firstSuspensionAfter)
                .Select(e => Copy(rowsById[e.Id]))]);
        }
    }

    /// <summary>
    /// Answers the treatment decomposer's span reads and bulk writes through the per-span forms, so a
    /// test sets up and verifies one span at a time: the open suspensions through
    /// <see cref="IStateSpanService.GetStateSpansAsync"/>, every write through
    /// <see cref="IStateSpanService.UpsertStateSpanAsync(StateSpan, WriteOrigin, CancellationToken)"/>.
    /// </summary>
    public static Mock<IStateSpanService> AnswersBatchFormsPerSpan(this Mock<IStateSpanService> mock)
    {
        mock
            .Setup(s => s.GetDeletedOverridesAsync(
                It.IsAny<IReadOnlyCollection<string?>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        mock
            .Setup(s => s.GetStateSpansAroundAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<IReadOnlyCollection<string?>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(OpenSuspension);
        mock
            .Setup(s => s.GetStateSpansAroundPastClampAsync(
                It.IsAny<StateSpanCategory>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<IReadOnlyCollection<string?>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(OpenSuspension);
        mock
            .Setup(s => s.UpsertStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Returns(async (IReadOnlyList<StateSpan> spans, WriteOrigin _, CancellationToken ct) =>
            {
                var written = new List<StateSpanUpsert>();
                foreach (var span in spans)
                    written.Add(new StateSpanUpsert(await mock.Object.UpsertStateSpanAsync(span, WriteOrigin.Live, ct) ?? span, UpsertOutcome.Created));
                return (IReadOnlyList<StateSpanUpsert>)written;
            });
        mock
            .Setup(s => s.UpdateStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Returns(async (IReadOnlyList<StateSpan> spans, WriteOrigin _, CancellationToken ct) =>
            {
                var written = new List<StateSpan?>();
                foreach (var span in spans)
                    written.Add(await mock.Object.UpsertStateSpanAsync(span, WriteOrigin.Live, ct) ?? span);
                return (IReadOnlyList<StateSpan?>)written;
            });
        return mock;

        async Task<IReadOnlyList<StateSpan>> OpenSuspension(
            StateSpanCategory category, DateTime from, DateTime through, IReadOnlyCollection<string?> sources, int following, CancellationToken ct) =>
            [.. await mock.Object.GetStateSpansAsync(
                category, PumpModeState.Suspended.ToString(), null, null, null, true, 1, 0, true, ct) ?? []];
    }

    private static IReadOnlyList<StateSpanUpsert> Upsert(
        List<StateSpan> rows, ISet<string>? deleted, IReadOnlyList<StateSpan> spans)
    {
        var stored = Snapshot(rows);
        var batchIds = spans.Select(s => s.OriginalId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var tracked = rows.Where(r => r.OriginalId is { } id && batchIds.Contains(id)).Select(r => EntityOf(r).Id).ToHashSet();
        var written = new List<(StateSpan Stored, UpsertOutcome? Outcome)>();
        foreach (var span in spans)
        {
            if (span.OriginalId is { } key && deleted?.Contains(key) == true)
            {
                written.Add((Copy(span), null));
                continue;
            }

            var previous = rows.Find(r => span.OriginalId is not null && r.OriginalId == span.OriginalId);
            var row = Copy(span);
            row.Id = span.OriginalId ?? Guid.NewGuid().ToString();
            row.SupersededById = null;
            if (previous is not null)
            {
                var before = EntityOf(previous);
                var storedSuperseder = before.SupersededById is { } by ? stored.GetValueOrDefault(by) : null;
                var superseder = before.SupersededById is { } pointer && tracked.Contains(pointer)
                    ? CurrentEntity(rows, pointer)
                    : storedSuperseder;
                var after = EntityOf(row);
                (after.EndTimestamp, after.SupersededById) = (before.EndTimestamp, before.SupersededById);
                var (end, supersededBy) = StateSpanSettlement.EndTaken(
                    after, span, SpanEndBy.Upload, StateSpanSettlement.LeftLine(before, after), storedSuperseder, superseder);
                row.EndTimestamp = end;
                row.SupersededById = supersededBy?.ToString();
                rows.Remove(previous);
            }

            rows.Add(row);
            written.Add((row, previous is not null ? UpsertOutcome.Updated : UpsertOutcome.Created));
        }

        Settle(rows, stored, [.. written.Where(w => w.Outcome is not null).Select(w => w.Stored)]);
        return [.. written.Select(w => new StateSpanUpsert(Copy(w.Stored), w.Outcome))];
    }

    /// <summary>
    /// Maps every span of the batch before deciding any end, so a superseder the batch moves is judged where
    /// it now starts, as the store's update does.
    /// </summary>
    private static IReadOnlyList<StateSpan?> Update(List<StateSpan> rows, IReadOnlyList<StateSpan> spans)
    {
        var stored = Snapshot(rows);
        var mapped = new List<(StateSpan Row, StateSpan Sent)>();
        var written = new List<StateSpan?>();
        foreach (var span in spans)
        {
            var index = rows.FindIndex(r => r.Id == span.Id);
            if (index < 0)
            {
                written.Add(null);
                continue;
            }

            var current = rows[index];
            var row = Copy(span);
            row.EndTimestamp = current.EndTimestamp;
            row.SupersededById = current.SupersededById;
            mapped.Add((row, span));
            rows[index] = row;
            written.Add(row);
        }

        var tracked = written.OfType<StateSpan>().Select(s => EntityOf(s).Id).ToHashSet();
        foreach (var (row, sent) in mapped)
        {
            var entity = EntityOf(row);
            var storedSuperseder = entity.SupersededById is { } by ? stored.GetValueOrDefault(by) : null;
            var superseder = entity.SupersededById is { } pointer && tracked.Contains(pointer)
                ? CurrentEntity(rows, pointer)
                : storedSuperseder;
            var (end, supersededBy) = StateSpanSettlement.EndTaken(
                entity, sent, SpanEndBy.Fold, StateSpanSettlement.LeftLine(stored[entity.Id], entity), storedSuperseder, superseder);
            row.EndTimestamp = end;
            row.SupersededById = supersededBy?.ToString();
        }

        Settle(rows, stored, [.. mapped.Select(m => m.Row).Distinct()]);
        return [.. written.Select(s => s is null ? null : Copy(s))];
    }

    /// <summary>
    /// What <see cref="StateSpanSettlement.SaveAsync"/> does once the rows are written: each of
    /// <paramref name="taken"/> that moved from where <paramref name="stored"/> has it first releases the rows
    /// it ended, then each exclusive span of <paramref name="taken"/> that the write changed, and each row it
    /// may now succeed, ends at its first live successor.
    /// </summary>
    private static void Settle(
        List<StateSpan> rows, IReadOnlyDictionary<Guid, StateSpanEntity> stored, IReadOnlyList<StateSpan> taken)
    {
        var moved = taken
            .Select(row => (Row: row, After: EntityOf(row)))
            .Where(t => stored.TryGetValue(t.After.Id, out var before) && StateSpanSettlement.Moved(before, t.After))
            .DistinctBy(t => t.After.Id)
            .ToDictionary(t => t.After.Id);
        foreach (var (row, after) in moved.Values)
        {
            if (after.SupersededById is { } by && moved.TryGetValue(by, out var superseder)
                && StateSpanSettlement.LeftBehind(after, stored[by], superseder.After))
                (row.EndTimestamp, row.SupersededById) = (null, null);
        }

        var arrivedEntities = taken.Select(EntityOf)
            .Where(e => StateSpanSuccession.ExclusiveCategories.Contains(e.Category)
                && !(stored.TryGetValue(e.Id, out var before) && Same(before, e)))
            .DistinctBy(e => e.Id)
            .ToList();
        if (moved.Count == 0 && arrivedEntities.Count == 0)
            return;

        var (entities, rowsById) = Mapped(rows);
        foreach (var entity in entities.Values.Where(e => e.SupersededById is { } by
                                                          && moved.ContainsKey(by) && !moved.ContainsKey(e.Id)).ToList())
        {
            var row = rowsById[entity.Id];
            if (!StateSpanSuccession.EndsAtSuperseder(entity, stored[entity.SupersededById!.Value].StartTimestamp))
            {
                row.SupersededById = null;
                continue;
            }

            var (end, supersededBy) = StateSpanSuccession.EndAt(
                FirstFollowing(entities.Values, entity, e => !moved.ContainsKey(e.Id)));
            row.EndTimestamp = end;
            row.SupersededById = supersededBy?.ToString();
        }

        (entities, rowsById) = Mapped(rows);
        var reaches = StateSpanSuccession.Reaches(arrivedEntities);
        var spans = entities.Values.Where(reaches).ToDictionary(e => e.Id);
        foreach (var entity in arrivedEntities)
            spans.TryAdd(entity.Id, entities[entity.Id]);

        var ends = spans.Values
            .Where(s => StateSpanSuccession.IsMovable(s, entities))
            .Where(s => StateSpanSuccession.ExclusiveCategories.Contains(s.Category))
            .Select(s => (s.Id, End: StateSpanSuccession.EndAt(FirstFollowing(entities.Values, s, _ => true))))
            .ToList();
        foreach (var (id, end) in ends)
        {
            rowsById[id].EndTimestamp = end.End;
            rowsById[id].SupersededById = end.SupersededById?.ToString();
        }
    }

    private static bool Same(StateSpanEntity before, StateSpanEntity after) =>
        (before.Category, before.State, before.StartTimestamp, before.EndTimestamp, before.SupersededById,
            before.Source, before.MetadataJson, before.LegacyId)
        == (after.Category, after.State, after.StartTimestamp, after.EndTimestamp, after.SupersededById,
            after.Source, after.MetadataJson, after.LegacyId);

    private static (Dictionary<Guid, StateSpanEntity> Entities, Dictionary<Guid, StateSpan> Rows) Mapped(List<StateSpan> rows)
    {
        var pairs = rows.Select(r => (Row: r, Entity: EntityOf(r))).ToList();
        return (pairs.ToDictionary(p => p.Entity.Id, p => p.Entity), pairs.ToDictionary(p => p.Entity.Id, p => p.Row));
    }

    private static Dictionary<Guid, StateSpanEntity> Snapshot(List<StateSpan> rows) => Mapped(rows).Entities;

    private static StateSpanEntity CurrentEntity(List<StateSpan> rows, Guid id) =>
        rows.Select(EntityOf).First(e => e.Id == id);

    private static StateSpanEntity? FirstFollowing(
        IEnumerable<StateSpanEntity> entities, StateSpanEntity open, Func<StateSpanEntity, bool> eligible) =>
        StateSpanSuccession.FirstFollowing(
            open,
            MapperHelpers.DeserializeJson<Dictionary<string, object>>(open.MetadataJson),
            entities.OrderBy(e => e.StartTimestamp).ThenBy(e => e.Id),
            eligible);

    private static StateSpanEntity EntityOf(StateSpan span)
    {
        var entity = StateSpanMapper.ToEntity(span);
        entity.SupersededById = Guid.TryParse(span.SupersededById, out var by) ? by : null;
        return entity;
    }

    private static StateSpan Copy(StateSpan span) => new()
    {
        Id = span.Id,
        Category = span.Category,
        State = span.State,
        StartTimestamp = span.StartTimestamp,
        EndTimestamp = span.EndTimestamp,
        Source = span.Source,
        Metadata = span.Metadata is null ? null : new Dictionary<string, object>(span.Metadata),
        OriginalId = span.OriginalId,
        SupersededById = span.SupersededById,
    };
}
