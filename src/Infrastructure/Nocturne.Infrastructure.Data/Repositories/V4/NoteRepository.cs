using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing note records in the database. A deduplication participant on top of
/// the sync-key upsert of <see cref="SyncUpsertRepositoryBase{TModel,TEntity}"/>.
/// </summary>
public class NoteRepository : SyncUpsertRepositoryBase<Note, NoteEntity>, INoteRepository
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NoteRepository"/> class.
    /// </summary>
    public NoteRepository(
        INocturneDbContextFactory contextFactory,
        IDuplicateLinker linker,
        IAuditContext auditContext,
        ILogger<NoteRepository> logger,
        IRecordChangePublisher? changes = null)
        : base(contextFactory, auditContext, logger, changes, linker: linker)
    {
    }

    /// <remarks>
    /// Notes of two treatments can hold one key: a treatment re-typed as a note keeps the key its dose had.
    /// </remarks>
    protected override bool KeepsRowsMatchedByLegacyId => true;

    /// <inheritdoc />
    protected override NoteEntity ToEntity(Note model) => NoteMapper.ToEntity(model);

    /// <inheritdoc cref="DecomposedTreatmentTables.IsStoredRecord"/>
    protected override bool UpdatesStored(NoteEntity stored, Note record) =>
        DecomposedTreatmentTables.IsStoredRecord(stored, () => ToEntity(record));

    /// <inheritdoc />
    protected override Note ToDomain(NoteEntity entity) => NoteMapper.ToDomainModel(entity);

    /// <inheritdoc />
    protected override void ApplyUpdate(NoteEntity target, Note source) => NoteMapper.UpdateEntity(target, source);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChartNote>> GetForChartAsync(DateTime from, DateTime to, int limit, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var notes = await PagedRead(
                ctx.Notes.AsNoTracking(), from, to, device: null, source: null, limit, offset: 0, descending: true, WithText)
            .ToListAsync(ct);
        if (notes.Count == 0)
            return [];

        return await ctx.LookUpPlannedForAsync<IReadOnlyList<ChartNote>>(notes.Count, async token =>
        {
            var groups = await GroupsOfOthersAsync(ctx, [.. notes.Select(n => n.CorrelationId).OfType<Guid>().Distinct()], token);
            var keys = await KeysOfOthersAsync(ctx, [.. notes.Select(n => LegacyIdCase.Stored(n.LegacyId)).OfType<string>().Distinct()], token);
            return
            [
                .. notes.Select(n => new ChartNote(
                    ToDomain(n),
                    !(n.CorrelationId is { } group && groups.Contains(group)) && !(LegacyIdCase.Stored(n.LegacyId) is { } key && keys.Contains(key)))),
            ];
        }, ct);
    }

    /// <summary>
    /// Which of <paramref name="groups"/> hold a record with a mark of its own. A copy that reads hide counts: the copy
    /// shown in its place has the mark.
    /// </summary>
    private static async Task<HashSet<Guid>> GroupsOfOthersAsync(NocturneDbContext ctx, Guid[] groups, CancellationToken ct)
    {
        if (groups.Length == 0)
            return [];

        return
        [
            .. await Of(ctx.Boluses).Union(Of(ctx.CarbIntakes)).Union(Of(ctx.BasalInjections))
                .Union(Of(ctx.BGChecks)).Union(Of(ctx.DeviceEvents)).ToListAsync(ct),
        ];

        IQueryable<Guid> Of<T>(IQueryable<T> rows) where T : V4TimeSeriesEntityBase =>
            rows.Where(e => e.CorrelationId != null && groups.Contains(e.CorrelationId.Value)).Select(e => e.CorrelationId!.Value);
    }

    /// <summary>
    /// Which of <paramref name="keys"/> a record that the chart draws over time was uploaded under. Such a record is
    /// found by its treatment id, since it has no index on its group, or no group.
    /// </summary>
    private static async Task<HashSet<string>> KeysOfOthersAsync(NocturneDbContext ctx, string[] keys, CancellationToken ct)
    {
        if (keys.Length == 0)
            return [];

        var ids = LegacyKeyCase.LookupForms<TempBasalEntity>(keys);
        var found = await ctx.TempBasals.Where(e => e.LegacyId != null && ids.Contains(e.LegacyId)).Select(e => e.LegacyId!)
            .Union(ctx.StateSpans.Where(e => e.LegacyId != null && ids.Contains(e.LegacyId)).Select(e => e.LegacyId!))
            .Union(ctx.ProfileActivations.Where(e => e.LegacyId != null && ids.Contains(e.LegacyId)).Select(e => e.LegacyId!))
            .ToListAsync(ct);
        return [.. found.Select(id => LegacyIdCase.Stored(id)!)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Note>> SearchAsync(string? text, int limit, int offset, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var found = await PagedRead(
                ctx.Notes.AsNoTracking(), from: null, to: null, device: null, source: null, limit, offset, descending: true,
                rows => WithWords(rows, text))
            .ToListAsync(ct);
        return [.. found.Select(ToDomain)];
    }

    /// <inheritdoc />
    public async Task<int> CountSearchAsync(string? text, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await Matching(ctx.Notes, from: null, to: null, device: null, source: null, rows => WithWords(rows, text)).CountAsync(ct);
    }

    private static IQueryable<NoteEntity> WithText(IQueryable<NoteEntity> notes) => notes.Where(n => n.Text.Trim() != "");

    private static IQueryable<NoteEntity> WithWords(IQueryable<NoteEntity> notes, string? text)
    {
        notes = WithText(notes);
        foreach (var word in (text ?? "").Split(default(char[]), StringSplitOptions.RemoveEmptyEntries).Distinct())
        {
            var pattern = $"%{word.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_")}%";
            notes = notes.Where(n => EF.Functions.ILike(n.Text, pattern, @"\"));
        }

        return notes;
    }
}
