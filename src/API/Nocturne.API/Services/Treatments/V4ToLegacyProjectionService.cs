using System.Diagnostics;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Entries;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Projects V4 granular records back into the legacy <see cref="Treatment"/> shape for v1/v2/v3 API
/// compatibility.
/// </summary>
/// <remarks>
/// This service is the read side of the dual-path architecture.
/// The write side (legacy record → V4 typed record) is handled by <see cref="ITreatmentDecomposer"/>.
/// Projection covers: <see cref="Bolus"/> and <see cref="CarbIntake"/> → <see cref="Treatment"/>,
/// <see cref="DeviceEvent"/> → <see cref="Treatment"/> using the legacy event-type map, and the
/// <see cref="StateSpan"/>s and <see cref="ProfileActivation"/>s a legacy treatment was decomposed
/// into back into that treatment.
/// <para>
/// Every treatment read projects records of both provenances, since treatments have no legacy table
/// left to supplement.
/// </para>
/// </remarks>
/// <seealso cref="IV4ToLegacyProjectionService"/>
/// <seealso cref="LegacyTreatmentTables"/>
internal class V4ToLegacyProjectionService : IV4ToLegacyProjectionService
{
    private readonly LegacyTreatmentRepositories _repositories;
    private readonly ITreatmentFoodService _treatmentFoodService;
    private readonly INocturneDbContextFactory _contexts;
    private readonly ILogger<V4ToLegacyProjectionService> _logger;

    public V4ToLegacyProjectionService(
        LegacyTreatmentRepositories repositories,
        ITreatmentFoodService treatmentFoodService,
        INocturneDbContextFactory contexts,
        ILogger<V4ToLegacyProjectionService> logger
    )
    {
        _repositories = repositories;
        _treatmentFoodService = treatmentFoodService;
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Treatment>> GetProjectedTreatmentsAsync(
        LegacyTreatmentRange range,
        CancellationToken ct = default
    )
    {
        await using var db = await _contexts.CreateAsync(ct);

        if (await PageStartAsync(db, range, ct) is { } start
            && await PageFromAsync(db, range, start, ct) is { } page)
            return page;

        var rows = await FetchAsync(table => table.InRangeAsync(_repositories, db, range, ct));
        var treatments = await AssembleAsync(db, rows, ct);

        return (range.Descending
                ? treatments.OrderByDescending(t => t.Mills)
                : treatments.OrderBy(t => t.Mills))
            .Take(range.Limit);
    }

    /// <summary>
    /// The page sizes read from a start (<see cref="PageStartAsync"/>). Below it each table's own limit reads little
    /// that the page leaves out, and above it so much of the tables is read that the start saves little.
    /// </summary>
    private const int MinLimitReadFromAStart = 200, MaxLimitReadFromAStart = 10_000;

    /// <summary>
    /// A time by which the newest <c>Limit</c> treatments of <paramref name="range"/> have probably all happened,
    /// or null when there are too few to say. Without it, each table is read to the full limit, and a table with few
    /// rows is read months further back than the page reaches.
    /// </summary>
    /// <remarks>
    /// Counted over the boluses and temp basals, each a treatment of its own, with a tenth to spare for one that is
    /// not served. It is only an estimate: <see cref="PageFromAsync"/> checks the page it gives.
    /// </remarks>
    private static async Task<DateTime?> PageStartAsync(NocturneDbContext db, LegacyTreatmentRange range, CancellationToken ct)
    {
        if (!range.Descending || range.IncludeDeleted
            || range.Limit is < MinLimitReadFromAStart or > MaxLimitReadFromAStart)
            return null;

        var count = range.Limit + range.Limit / 10;
        var start = await LegacyTreatmentTables.NewestDoseTimes(db, range.From, range.To, count)
            .Skip(count - 1)
            .Select(t => (DateTime?)t)
            .FirstOrDefaultAsync(ct);
        return start?.ToMills().ToUtcDateTime();
    }

    /// <summary>
    /// The page of <paramref name="range"/> read back to <paramref name="start"/> only, or null when that does not
    /// hold a full page.
    /// </summary>
    /// <remarks>
    /// A meal has its bolus's time and may have carbs from before <paramref name="start"/>, or carbs from after it whose
    /// bolus is from before it, so the other half of each is read by its correlation, unless <paramref name="range"/>
    /// leaves it out. The full read serves a meal in two when its other half is past the row limit of its table; this
    /// one serves it whole. When the treatments from <paramref name="start"/> on fill the page, no older one is on it.
    /// </remarks>
    private async Task<IReadOnlyList<Treatment>?> PageFromAsync(
        NocturneDbContext db, LegacyTreatmentRange range, DateTime start, CancellationToken ct)
    {
        var rows = await FetchAsync(table => table.InRangeAsync(_repositories, db, range with { From = start }, ct));
        var correlations = rows
            .Where(r => r.Record is Bolus or CarbIntake)
            .Select(r => ((IV4Record)r.Record).CorrelationId)
            .OfType<Guid>()
            .ToHashSet();
        await AddRowsOfHiddenPrimariesAsync(db, rows, correlations, (start, range.To), (range.From, range.To), ct);
        if (correlations.Count > 0)
        {
            var seen = rows.Select(RecordId).ToHashSet();
            foreach (var table in LegacyTreatmentTables.MealTables)
            {
                var correlated = await LegacyTreatmentTables.GuardedAsync(
                    table, _logger, () => table.InWindowByCorrelationAsync(
                        db, correlations, range.From, start.AddMicroseconds(-1), includeDeleted: false, ct), []);
                rows.AddRange(correlated.Where(row => seen.Add(RecordId(row))));
            }
        }

        var startMills = start.ToMills();
        var page = (await AssembleAsync(db, rows, ct))
            .Where(t => t.Mills >= startMills)
            .OrderByDescending(t => t.Mills)
            .Take(range.Limit)
            .ToList();
        return page.Count == range.Limit ? page : null;
    }

    /// <summary>
    /// Adds to <paramref name="rows"/>, read from <paramref name="part"/> of a window, and to their
    /// <paramref name="correlations"/> what a read of all of <paramref name="window"/> reaches through a primary that is
    /// wrongly flagged as a copy (<see cref="ILegacyKeyedTreatmentTable.HiddenPrimariesAsync"/>).
    /// </summary>
    /// <remarks>
    /// Such a group is served as its primary, but read as another record of it, which can lie outside the part read and
    /// can have another correlation. A meal of a correlation found this way can have a half that is hidden too, so its
    /// correlation is looked up in turn.
    /// </remarks>
    private async Task AddRowsOfHiddenPrimariesAsync(
        NocturneDbContext db, List<FetchedRecord> rows, HashSet<Guid> correlations,
        (DateTime? From, DateTime? To) part, (DateTime? From, DateTime? To) window, CancellationToken ct)
    {
        var meals = LegacyTreatmentTables.MealTables;
        var linked = LegacyTreatmentTables.ByServedPrecedence.Where(t => t.LinkedAs is not null).ToList();
        var hidden = linked
            .Select(t => t.HiddenIds(db, meals.Contains(t) ? correlations : [], part.From, part.To))
            .Aggregate((all, ofTable) => all.Concat(ofTable));
        var hiddenIds = await db.LookUpPlannedForAsync(correlations.Count, token => hidden.ToArrayAsync(token), ct);
        if (!await DuplicateGroupServing.AnyMisflaggedAsync(
                db, [.. linked.Select(t => t.LinkedAs!.Value)], hiddenIds,
                [.. rows.Where(r => meals.Contains(r.Table)).Select(RecordId)], ct))
            return;

        var seen = rows.Select(RecordId).ToHashSet();
        foreach (var table in linked.Except(meals))
            Add(await HiddenAsync(table, []));

        IReadOnlyCollection<Guid> unread = [.. correlations];
        do
        {
            var found = new List<HiddenPrimary>();
            foreach (var table in meals)
                found.AddRange(await HiddenAsync(table, unread));
            Add(found);
            unread = [.. found.Select(group => group.CorrelationId).OfType<Guid>().Where(correlations.Add)];
        }
        while (unread.Count > 0);

        async Task<IReadOnlyList<HiddenPrimary>> HiddenAsync(ILegacyKeyedTreatmentTable table, IReadOnlyCollection<Guid> carrying)
        {
            var records = await db.LookUpPlannedForAsync(
                carrying.Count, token => table.HiddenIds(db, carrying, part.From, part.To).ToListAsync(token), ct);
            if (meals.Contains(table))
                records.AddRange(rows.Where(r => r.Table == table).Select(RecordId));
            return await table.HiddenPrimariesAsync(db, records, ct);
        }

        void Add(IEnumerable<HiddenPrimary> groups) =>
            rows.AddRange(groups
                .SelectMany(group => group.Shown)
                .Where(member => !(member.At < window.From) && !(member.At > window.To) && seen.Add(RecordId(member.Row)))
                .Select(member => member.Row));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Treatment>> GetDosesByRangeAsync(long fromMills, long toMills, CancellationToken ct = default)
    {
        var (from, to) = (fromMills.ToUtcDateTime(), toMills.ToUtcDateTime());
        if (HistoryReadWindow.Current is not { } window || from < window.From - HeldDosesBefore || to > window.To)
            return DosesWithin(await ReadDosesAsync(from, to, ct), from, to);

        var held = await HistoryReadWindow.HeldAsync(
            this, nameof(DoseRecords), () => ReadDosesAsync(window.From - HeldDosesBefore, window.To, ct));
        return await HistoryReadWindow.BetweenChangesAsync(
            this, nameof(DosesWithin), [from, to],
            (_, _) => Task.FromResult(held.Rows.Select(StartOf).ToList()),
            () => Task.FromResult(DosesWithin(held, from, to)));
    }

    /// <summary>The look-back of the last carbs and the last bolus, with the millisecond a bound is cut by.</summary>
    private static readonly TimeSpan HeldDosesBefore = TimeSpan.FromHours(24) + TimeSpan.FromMilliseconds(1);

    /// <param name="Rows">
    /// The boluses, carb intakes and parts of doses as they are stored: which of them a range serves a duplicate group
    /// at depends on the range, and the record served there can lie outside it.
    /// </param>
    /// <param name="Serving">How each table serves any part of its rows.</param>
    /// <param name="Parts">What the parts beside them are served with, which no range changes.</param>
    private sealed record DoseRecords(
        IReadOnlyList<FetchedRecord> Rows,
        IReadOnlyDictionary<ILegacyTreatmentTable, Func<IReadOnlyList<FetchedRecord>, IReadOnlyList<FetchedRecord?>>> Serving,
        PageParts Parts);

    private static IReadOnlyList<FetchedRecord> Served(
        IEnumerable<FetchedRecord> rows,
        IReadOnlyDictionary<ILegacyTreatmentTable, Func<IReadOnlyList<FetchedRecord>, IReadOnlyList<FetchedRecord?>>> serving) =>
        [.. rows.GroupBy(r => r.Table).SelectMany(part => serving[part.Key]([.. part])).OfType<FetchedRecord>()];

    private async Task<DoseRecords> ReadDosesAsync(DateTime from, DateTime to, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var range = LegacyTreatmentRange.FromMills(from.ToMills(), to.ToMills(), int.MaxValue, descending: true);
        var rows = new List<FetchedRecord>();
        var serving = new Dictionary<ILegacyTreatmentTable, Func<IReadOnlyList<FetchedRecord>, IReadOnlyList<FetchedRecord?>>>();
        foreach (var table in LegacyTreatmentTables.CorrelatedTables)
        {
            List<FetchedRecord> read =
                [.. (await table.InRangeAsync(_repositories, db, range, ct)).Where(r => r.Record is not TempBasal { ExtendedBolusRate: null })];
            serving[table] = await table.ServingOfAsync(db, read, ct);
            rows.AddRange(read);
        }

        return new DoseRecords(rows, serving, await PartsBesideAsync(db, Served(rows, serving), ct));
    }

    /// <summary>The doses a read of the range gives: a meal is one only where its bolus and its carbs are both in it.</summary>
    private static IReadOnlyList<Treatment> DosesWithin(DoseRecords doses, DateTime from, DateTime to) =>
        LegacyTreatmentTables.Assemble(
            [.. Served(doses.Rows.Where(r => StartOf(r) >= from && StartOf(r) <= to), doses.Serving).Where(r => !doses.Parts.Holds(r))],
            CarbFoodIndex.Empty,
            parts: doses.Parts.Stored,
            carbsTakenAway: doses.Parts.CarbsTakenAway);

    /// <summary>The records of one table <see cref="GetProjectedTreatmentsAtAsync"/> reads at each instant.</summary>
    private const int RowsPerInstant = 100;

    /// <inheritdoc />
    public async Task<IEnumerable<Treatment>> GetProjectedTreatmentsAtAsync(
        IReadOnlyCollection<long> instants,
        CancellationToken ct = default
    )
    {
        var at = instants.Distinct().Select(mills => mills.ToUtcDateTime()).ToList();
        if (at.Count == 0)
            return [];

        await using var db = await _contexts.CreateAsync(ct);
        var rows = new List<FetchedRecord>();
        foreach (var table in LegacyTreatmentTables.Lookups)
            rows.AddRange(await FetchSafe(table, t => t.AtAsync(db, at, RowsPerInstant, ct)));

        return await AssembleAsync(db, rows, ct, pairedWithin: StartOf);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Treatment>> GetProjectedTogetherAsync(
        IReadOnlyCollection<IV4Record> records, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await AssembleAsync(db, LegacyTreatmentTables.Fetched(records), ct, alone: true);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Treatment>> GetProjectedOfCorrelationsAsync(
        IReadOnlyCollection<Guid> correlationIds, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.LookUpPlannedForAsync(correlationIds.Count, async token =>
        {
            var rows = new List<FetchedRecord>();
            foreach (var table in LegacyTreatmentTables.CorrelatedTables)
                rows.AddRange(await table.LiveByCorrelationAsync(db, correlationIds, token));
            return await AssembleAsync(db, rows, token);
        }, ct);
    }

    /// <inheritdoc />
    public async Task<StoredUpload?> GetUploadAsync(IReadOnlyCollection<IV4Record> records, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var rows = LegacyTreatmentTables.Fetched(records);
        if ((await AssembleAsync(db, rows, ct, alone: true, asStored: true)).FirstOrDefault() is not { } upload)
            return null;

        var shown = new HashSet<Guid>();
        foreach (var table in rows.GroupBy(row => row.Table))
            shown.UnionWith((await table.Key.LiveByIdAsync(db, [.. table.Select(RecordId)], ct)).Select(RecordId));
        return new StoredUpload(upload, IsCopy: !rows.All(row => shown.Contains(row.Id)));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GroupCopy>> GetCopiesAsync(
        IReadOnlyCollection<StoredTreatmentRow> rows, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var copies = new List<GroupCopy>();
        foreach (var model in rows.GroupBy(row => row.Model))
        {
            foreach (var table in LegacyTreatmentTables.All.Where(table => table.Model == model.Key))
            {
                var groups = await table.CopiesAsync(db, [.. model.Select(row => row.Id)], new HashSet<Guid>(), ct);
                copies.AddRange(groups.SelectMany(group => group.Members).Select(member => member.Record switch
                {
                    IV4Record record => new GroupCopy(new(model.Key, record.Id), record.DataSource),
                    StateSpanEntity span => new GroupCopy(new(model.Key, span.Id), span.Source),
                    _ => throw new UnreachableException(),
                }));
            }
        }

        return copies;
    }

    /// <inheritdoc />
    public async Task<Treatment?> GetUploadedStateSpanTreatmentAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await FindStateSpanAsync(db, id, ct, uploaded: true) is { } row
            ? (await AssembleAsync(db, [row], ct, asStored: true)).Single()
            : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Treatment>> GetUploadsAtAsync(IReadOnlyCollection<long> instants, CancellationToken ct = default)
    {
        var at = instants.Distinct().Select(mills => mills.ToUtcDateTime()).ToList();
        if (at.Count == 0)
            return [];

        await using var db = await _contexts.CreateAsync(ct);
        var rows = await FetchAsync(table => table.UploadsAtAsync(db, at, ct));
        return await AssembleAsync(db, rows, ct, pairedWithin: StartOf, asStored: true);
    }

    private static DateTime StartOf(FetchedRecord row) => row.Record switch
    {
        IV4Record record => record.Timestamp,
        StateSpanEntity span => span.StartTimestamp,
        _ => throw new UnreachableException(),
    };

    /// <inheritdoc />
    public async Task<Treatment?> GetLatestProjectedTreatmentAsync(
        string eventType, long fromMills, long toMills, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var rows = await LegacyTreatmentTables.LatestOfTypeAsync(
            _repositories, db, eventType, fromMills.ToUtcDateTime(), toMills.ToUtcDateTime(), ct);

        return (await AssembleAsync(db, rows, ct)).FirstOrDefault();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Each table pages independently on a millisecond boundary; see <see cref="HistoryPage"/>.
    /// </remarks>
    public async Task<IEnumerable<Treatment>> GetProjectedTreatmentsModifiedSinceAsync(
        long lastModifiedMills, int limit, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        using var horizon = HistoryHorizon.Share();
        var perTable = new List<(ILegacyTreatmentTable Table, int Order, IReadOnlyList<FetchedRecord> Rows)>();
        foreach (var table in LegacyTreatmentTables.All)
        {
            var rows = await FetchSafe(
                table, t => t.ModifiedSinceAsync(db, lastModifiedMills, limit, _logger, ct));
            perTable.Add((table, LegacyTreatmentTables.OrderOf(table), rows));
        }

        // The page is cut on raw row stamps and only then paired. Each type contributes its own
        // oldest rows, so this merge holds the globally-oldest `limit`, and every row left behind is
        // strictly newer than every row returned. Pairing before the cut breaks that: a meal carries
        // its newer constituent's stamp, so it can sort past the cut while the cursor (max(srvModified)
        // over the page) still advances beyond the older constituent's own row, which is then never
        // fetched again. Pairing after the cut leaves each half's own row on a page: a pair split by the
        // cut arrives whole with its older half, and again with its newer one.
        var ordered = perTable
            .SelectMany(p => p.Rows.Select(row => (Row: row, p.Order)))
            .OrderBy(x => x.Row.Modified)
            .ThenBy(x => x.Order)
            .ThenBy(x => RecordId(x.Row))
            .ToList();

        var page = ordered.Take(limit).Select(x => x.Row).ToList();

        if (page.Count > 0)
            page = ExtendToMillisecondAsync(page, ordered);

        var newest = page.Count == 0 ? (DateTime?)null : page.Max(r => r.Modified);
        page = await WithLiveMealPartnersAsync(db, page, ct);

        var treatments = await AssembleAsync(db, page, ct, newest);

        return treatments.OrderBy(t => t.SrvModified ?? t.Mills);
    }

    /// <summary>
    /// Extends a merged page to the end of its last row's millisecond from the rows already fetched.
    /// Every table's own page ends on a millisecond boundary, so the row that set the merged cut
    /// carries its whole tie group into that page; the merge can still cut a group whose members
    /// span tables, which is what this completes.
    /// </summary>
    private static List<FetchedRecord> ExtendToMillisecondAsync(
        List<FetchedRecord> page,
        IReadOnlyList<(FetchedRecord Row, int Order)> ordered)
    {
        var lastMills = page[^1].Modified.ToMills();
        var seen = page.Select(RecordId).ToHashSet();

        foreach (var (row, _) in ordered)
        {
            if (row.Modified.ToMills() == lastMills
                && seen.Add(RecordId(row)))
            {
                page.Add(row);
            }
        }

        return page
            .OrderBy(r => r.Modified)
            .ThenBy(r => LegacyTreatmentTables.OrderOf(r.Table))
            .ThenBy(RecordId)
            .ToList();
    }

    /// <summary>
    /// Adds to <paramref name="page"/> the live boluses and carb intakes correlated with one in it, stamped with the
    /// newest of those on the page. A live meal is served under its bolus id, so a change of one half alone changes what
    /// the other reads as: carbs that changed would arrive as a treatment of their own beside the meal the client
    /// holds, carbs left of a deleted bolus become one, a bolus loses deleted carbs, and an amount that changed can put
    /// other carbs or another bolus of the group in the meal. No other row moved, so without this the client keeps what
    /// it held. Stamped at or below the page's newest row, the added rows leave its cursor where it was.
    /// </summary>
    private async Task<List<FetchedRecord>> WithLiveMealPartnersAsync(
        NocturneDbContext db,
        List<FetchedRecord> page, CancellationToken ct)
    {
        var changed = new Dictionary<Guid, DateTime>();
        foreach (var row in page.Where(r => r.Record is Bolus or CarbIntake))
        {
            if (((IV4Record)row.Record).CorrelationId is not { } correlationId)
                continue;
            if (!changed.TryGetValue(correlationId, out var stamp) || row.Modified > stamp)
                changed[correlationId] = row.Modified;
        }

        if (changed.Count == 0)
            return page;

        var seen = page.Select(RecordId).ToHashSet();
        var partners = new List<FetchedRecord>();
        foreach (var table in LegacyTreatmentTables.MealTables)
        {
            var live = await FetchSafe(table, t => db.LookUpPlannedForAsync(
                changed.Count, token => t.LiveByCorrelationAsync(db, changed.Keys, token), ct));
            partners.AddRange(live
                .Where(row => seen.Add(RecordId(row)))
                .Select(row => row with { Modified = changed[((IV4Record)row.Record).CorrelationId!.Value] }));
        }

        var withheld = await LoopRecords.WithheldAsync(db, [.. partners.Select(RecordId)], ct);
        return [.. page, .. partners.Where(row => !withheld.Contains(row.Id))];
    }

    private static Guid RecordId(FetchedRecord row) => row.Id;

    /// <inheritdoc />
    /// <remarks>
    /// An id resolves when it is the span's primary key, the 24-hex ObjectId served for that key, or
    /// the treatment id the span was written under, verbatim or as the ObjectId it is served as.
    /// </remarks>
    public async Task<Treatment?> GetProjectedStateSpanTreatmentAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await FindStateSpanAsync(db, id, ct) is { } row
            ? (await AssembleAsync(db, [row], ct)).Single()
            : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, ServedGroup>> GetServedGroupsAsync(
        IReadOnlyCollection<IV4Record> records, CancellationToken ct = default)
    {
        var byTable = records
            .GroupBy(r => LegacyTreatmentTables.ByServedPrecedence.FirstOrDefault(t => t.Model == r.GetType()))
            .Where(g => g.Key is not null)
            .ToList();
        if (byTable.Count == 0)
            return new Dictionary<Guid, ServedGroup>();

        await using var db = await _contexts.CreateAsync(ct);
        var groups = new Dictionary<Guid, ServedGroup>();
        foreach (var table in byTable)
        {
            foreach (var (named, group) in await table.Key!.ServedGroupsAsync(db, [.. table.Select(r => r.Id)], ct))
                groups[named] = group;
        }

        return groups;
    }

    /// <inheritdoc />
    public async Task<ServedRows> GetServedAroundAsync(
        IReadOnlyCollection<StoredTreatmentRow> rows, Guid? joins = null, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.LookUpPlannedForAsync(rows.Count, async token =>
        {
            var found = await AroundAsync(db, rows, token, joins);
            return new ServedRows(rows, found, await AssembleAsync(db, await ShownAsync(db, found, token), token));
        }, ct);
    }

    /// <inheritdoc />
    public async Task<ServedRows> GetServedNowAsync(ServedRows before, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.LookUpPlannedForAsync(before.Around.Count, async token =>
        {
            var rows = await AroundAsync(db, before.Written, token);
            rows.UnionWith(before.Around);
            return new ServedRows(before.Written, rows, await AssembleAsync(db, await ShownAsync(db, rows, token), token));
        }, ct);
    }

    /// <summary>The rows a write of <paramref name="rows"/> can change the serving of, themselves included.</summary>
    /// <remarks>
    /// A record holding a Note is found before the meals, since its treatment can be one, and the Notes last, since
    /// they are served as part of whatever was found.
    /// </remarks>
    /// <param name="db">The read's context.</param>
    /// <param name="rows">The rows.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <param name="joins">The correlation id the write moves the rows to, if any.</param>
    private static async Task<HashSet<StoredTreatmentRow>> AroundAsync(
        NocturneDbContext db, IReadOnlyCollection<StoredTreatmentRow> rows, CancellationToken ct, Guid? joins = null)
    {
        var noteTable = LegacyTreatmentTables.KeyedTableOf<Note>();
        var around = await WithCopiesAsync(db, rows, ct);
        if (joins is { } joined)
        {
            foreach (var table in LegacyTreatmentTables.CorrelatedTables)
                around.AddRange(await table.LiveByCorrelationAsync(db, [joined], ct));
        }

        var noteKeys = around.Select(r => r.Record).OfType<Note>().Select(n => n.LegacyId).OfType<string>().Distinct().ToList();
        if (noteKeys.Count > 0)
        {
            foreach (var table in LegacyTreatmentTables.All.Where(t => t != noteTable))
                around.AddRange(await table.LiveByTreatmentKeyAsync(db, noteKeys, ct));
        }

        around.AddRange(await PartnersAsync(db, around, ct));
        var correlationIds = around.Select(r => (r.Record as IV4Record)?.CorrelationId).OfType<Guid>().Distinct().ToList();
        if (correlationIds.Count > 0)
        {
            foreach (var table in LegacyTreatmentTables.DosePartTables)
                around.AddRange(await table.LiveByCorrelationAsync(db, correlationIds, ct));
        }

        var keys = around.Select(r => LegacyTreatmentTables.ServedKey(r.Record)).OfType<string>().Distinct().ToList();
        if (keys.Count > 0)
            around.AddRange(await noteTable.LiveByTreatmentKeyAsync(db, keys, ct));

        return RowsOf(around);
    }

    private static HashSet<StoredTreatmentRow> RowsOf(IEnumerable<FetchedRecord> records) =>
        [.. records.Select(r => new StoredTreatmentRow(r.Table.Model, r.Id))];

    private static async Task<List<FetchedRecord>> WithCopiesAsync(
        NocturneDbContext db, IReadOnlyCollection<StoredTreatmentRow> rows, CancellationToken ct)
    {
        var records = new List<FetchedRecord>();
        foreach (var table in LegacyTreatmentTables.All)
        {
            var ofTable = IdsOf(rows, table);
            if (ofTable.Count > 0)
                records.AddRange(await table.WithCopiesAsync(db, ofTable, ct));
        }

        return records;
    }

    private static async Task<List<FetchedRecord>> ShownAsync(
        NocturneDbContext db, IReadOnlyCollection<StoredTreatmentRow> rows, CancellationToken ct)
    {
        var shown = new List<FetchedRecord>();
        foreach (var table in LegacyTreatmentTables.All)
        {
            var ofTable = IdsOf(rows, table);
            if (ofTable.Count > 0)
                shown.AddRange(await table.LiveByIdAsync(db, ofTable, ct));
        }

        return shown;
    }

    private static List<Guid> IdsOf(IEnumerable<StoredTreatmentRow> rows, ILegacyTreatmentTable table) =>
        [.. rows.Where(r => r.Model == table.Model).Select(r => r.Id).Distinct()];

    private readonly record struct ChangedRow(FetchedRecord Row, bool Created);

    /// <inheritdoc />
    /// <remarks>
    /// A record is served apart or as part of another depending on which copies reads show, so a hidden record
    /// can change what its correlation partners are served as: the carbs of a meal whose bolus is hidden get a
    /// treatment of their own, as does a Note, and a bolus whose carbs are hidden loses them. Of a re-sent
    /// treatment named by a copy the write left as it was, every record reads show is an update, as the re-send
    /// of any other treatment is. A group the write started is a create, also when another write has taken it over
    /// since: that write told of a group clients did not hold yet.
    /// </remarks>
    public async Task<ServedCopies> GetServedCopiesAsync(CopyWrite write, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var groups = new List<ShownCopies>();
        foreach (var table in LegacyTreatmentTables.All)
        {
            var ofTable = write.Linked.Hidden[table.Model]
                .Union(write.Unshown[table.Model]).Union(write.Linked.Joined[table.Model]).ToList();
            if (ofTable.Count > 0)
                groups.AddRange(await table.CopiesAsync(db, ofTable, write.Inserted, ct));
        }

        var hidden = write.Linked.Hidden.SelectMany(ids => ids).ToHashSet();
        var joined = write.Linked.Joined.SelectMany(ids => ids).ToHashSet();
        if (db.HistoryClamped)
            groups.RemoveAll(g => !g.HasStored && g.Members.All(m => joined.Contains(m.Id)));
        var unshown = write.Unshown.SelectMany(ids => ids).ToHashSet();
        var members = groups.SelectMany(g => g.Members).DistinctBy(RecordId).ToList();
        var grouped = members.Select(RecordId).ToHashSet();
        var records = new HashSet<Guid>(grouped);
        var replaced = members
            .Where(m => write.Linked.Outranked.Contains(m.Id) && !write.Inserted.Contains(m.Id))
            .Select(m => m.Record)
            .OfType<IV4Record>()
            .Where(r => r.CorrelationId is not null)
            .ToLookup(r => r.CorrelationId!.Value);
        var partners = await PartnersAsync(db, members.Where(m => hidden.Contains(m.Id) || unshown.Contains(m.Id)), ct);
        var resent = members.Where(m => unshown.Contains(m.Id))
            .Select(m => (m.Record as IV4Record)?.CorrelationId).OfType<Guid>().ToHashSet();

        bool HeldABolus(Guid correlationId) =>
            replaced[correlationId].Any(r => r is Bolus)
            || partners.Any(p => p.Record is Bolus bolus && bolus.CorrelationId == correlationId && !write.Inserted.Contains(p.Id));

        var changed = new List<ChangedRow>();
        foreach (var group in groups)
        {
            var stored = group.Members.Where(m => !write.Inserted.Contains(m.Id)).ToList();
            var startedHere = stored.Count == 0
                || group.Members.Any(m => write.Inserted.Contains(m.Id) && !joined.Contains(m.Id));
            var changes = startedHere
                || group.Filled
                || write.Inserted.Contains(group.Shown.Id)
                || unshown.Contains(group.Shown.Id)
                || stored.Any(m => hidden.Contains(m.Id) || write.Updated.Contains(m.Id));
            if (!changes)
                continue;

            var wasPartOfAMeal = group.Members.Any(m =>
                m.Record is CarbIntake { CorrelationId: { } meal } carbs
                && replaced[meal].Any(r => r.Id == carbs.Id)
                && HeldABolus(meal));
            changed.Add(new ChangedRow(group.Shown, startedHere || wasPartOfAMeal));
        }

        foreach (var row in partners)
        {
            var record = (IV4Record)row.Record;
            var lost = replaced[record.CorrelationId!.Value].ToList();
            var servedApartNow = record switch
            {
                Note => lost.Count > 0,
                CarbIntake => lost.Any(r => r is Bolus),
                _ => false,
            };
            var losesCarbs = record is Bolus && lost.Any(r => r is CarbIntake);
            var isNew = !grouped.Contains(row.Id) && write.Inserted.Contains(row.Id);
            var written = isNew
                || resent.Contains(record.CorrelationId!.Value)
                || (!grouped.Contains(row.Id) && write.Updated.Contains(row.Id));
            if (written)
                records.Add(row.Id);
            if (written || servedApartNow || losesCarbs)
                changed.Add(new ChangedRow(row, servedApartNow || isNew));
        }

        var served = changed.Count == 0 ? [] : await ServedAsync(db, changed, write.Inserted.Except(joined).ToHashSet(), ct);
        var created = served.Where(c => c.Created).Select(c => c.Served.Id).ToHashSet();
        var insertedIds = write.Inserted.Select(id => id.ToString())
            .Concat(members.Where(m => write.Inserted.Contains(m.Id)).Select(m => (m.Record as IV4Record)?.LegacyId))
            .ToHashSet();
        // Clients were told of a group left out here under another id, before the older row was linked to it.
        var byTold = served.ToLookup(c => c.Created || created.Contains(c.Served.Id) || !insertedIds.Contains(c.Served.Id));
        var leftOut = byTold[false].Select(c => c.Served).ToList();
        records.ExceptWith(leftOut.Select(t => t.RecordId).OfType<Guid>().Where(joined.Contains));
        // Carbs that joined no group clients hold were told of only by the meal left out.
        var carbsLeftOut = leftOut.Select(t => t.CarbsRecordId).OfType<Guid>().ToHashSet();
        records.ExceptWith(carbsLeftOut
            .Union(groups.Where(g => carbsLeftOut.Contains(g.Shown.Id)).SelectMany(g => g.Members.Select(m => m.Id)))
            .Where(id => write.Inserted.Contains(id) && !joined.Contains(id)));
        var untold = joined.Where(id => !records.Contains(id) && (db.HistoryClamped || grouped.Contains(id))).ToHashSet();
        return new ServedCopies(records, [.. byTold[true]], untold)
        {
            Groups = RowsOf(groups),
            Removed = await CarbsTakenIntoMealsAsync(db, write, groups, [.. byTold[true].Select(c => c.Served)], ct),
        };
    }

    /// <summary>
    /// The carbs <paramref name="write"/> made part of one of <paramref name="served"/> that were a treatment of their own
    /// before, marked deleted, as history lists them (<see cref="TombstonesOfMealCarbs"/>). Clients hold them under the id
    /// their duplicate group is served by, whichever copy was shown.
    /// </summary>
    private static async Task<IReadOnlyList<Treatment>> CarbsTakenIntoMealsAsync(
        NocturneDbContext db, CopyWrite write, IReadOnlyList<ShownCopies> groups, IReadOnlyList<Treatment> served, CancellationToken ct)
    {
        var shownBefore = new Dictionary<Guid, FetchedRecord?>();
        foreach (var group in groups.Where(g => g.Shown.Record is Bolus or CarbIntake))
        {
            var replaced = group.Members
                .Where(m => m.Id != group.Shown.Id && write.Linked.Outranked.Contains(m.Id) && !write.Inserted.Contains(m.Id))
                .Select(m => (FetchedRecord?)m)
                .FirstOrDefault();
            if (write.Inserted.Contains(group.Shown.Id) || replaced is not null)
                shownBefore[group.Shown.Id] = replaced;
        }

        var meals = served
            .Where(t => t is { RecordId: { } bolus, CarbsRecordId: { } carbs } && (shownBefore.ContainsKey(bolus) || shownBefore.ContainsKey(carbs)))
            .DistinctBy(t => t.CarbsRecordId)
            .ToList();
        if (meals.Count == 0)
            return [];

        var carbsTable = LegacyTreatmentTables.KeyedTableOf<CarbIntake>();
        var shown = await ServeAsync(db, await carbsTable.LiveByIdAsync(db, [.. meals.Select(t => t.CarbsRecordId!.Value)], ct), ct);
        List<(FetchedRecord Now, FetchedRecord Before)> taken =
        [
            .. shown.Select(row => (Now: row, Before: shownBefore.TryGetValue(row.Id, out var was) ? was : row))
                .Where(row => row.Before is { } before && !write.Inserted.Contains(before.Id))
                .Select(row => (row.Now, row.Before!.Value)),
        ];
        var beside = (await PartnersAsync(db, taken.Select(row => row.Before), ct))
            .Where(row => !write.Inserted.Contains(row.Id) && !shownBefore.ContainsKey(row.Id))
            .Concat(shownBefore.Values.OfType<FetchedRecord>())
            .Select(row => row.Record).OfType<IV4Record>()
            .Where(record => record.CorrelationId is not null)
            .DistinctBy(record => record.Id)
            .ToLookup(record => record.CorrelationId!.Value);

        return [.. taken.Where(row => !WasInAMeal(row.Before)).Select(row => ApartTombstone(row.Now))];

        bool WasInAMeal(FetchedRecord carbs) =>
            ((CarbIntake)carbs.Record).CorrelationId is { } group
            && beside[group].Any(record => record is Bolus)
            && LegacyTreatmentTables.MealHalf(beside[group].OfType<CarbIntake>())?.Id == carbs.Id;
    }

    private static IReadOnlyList<IReadOnlyList<Guid>> RowsOf(IEnumerable<ShownCopies> groups) =>
        [.. groups.Select(g => (IReadOnlyList<Guid>)[.. g.Members.Select(m => m.Id)])];

    /// <inheritdoc />
    public async Task<ServedByRows> GetServedRowsAsync(IReadOnlyCollection<Guid> rows, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.LookUpPlannedForAsync(rows.Count, token => ReadServedRowsAsync(db, _ => rows, withGoneParts: true, token), ct);
    }

    /// <inheritdoc />
    public async Task<ServedByRows> GetServedRecordsAsync(IReadOnlyCollection<StoredTreatmentRow> rows, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.LookUpPlannedForAsync(
            rows.Count, token => ReadServedRowsAsync(db, table => IdsOf(rows, table), withGoneParts: false, token), ct);
    }

    private async Task<ServedByRows> ReadServedRowsAsync(
        NocturneDbContext db, Func<ILegacyTreatmentTable, IReadOnlyCollection<Guid>> rowsOf, bool withGoneParts, CancellationToken ct)
    {
        var none = new HashSet<Guid>();
        var groups = new List<ShownCopies>();
        var shown = new List<FetchedRecord>();
        var gone = new HashSet<string>();
        var inPlaceOf = new Dictionary<Guid, IReadOnlySet<string>>();
        var deleted = new List<(FetchedRecord Row, IReadOnlySet<string> Ids)>();
        foreach (var table in LegacyTreatmentTables.All)
        {
            var rows = rowsOf(table);
            if (rows.Count == 0)
                continue;

            var copies = await table.CopiesAsync(db, rows, inserted: none, ct);
            groups.AddRange(copies);
            shown.AddRange(copies.Select(g => g.Shown));
            shown.AddRange(await table.LiveByIdAsync(
                db, [.. rows.Except(copies.SelectMany(g => g.Members.Select(m => m.Id)))], ct));
            foreach (var before in await table.BeforeDeleteAsync(db, rows, copies: none, ct))
            {
                List<FetchedRecord> taken = [before.Shown, .. before.Hidden];
                // After several deletes in one group, the row that led it when clients were told is not known.
                var ids = taken.Select(row => table.Project(row.Record, CarbFoodIndex.Empty).Id)
                    .Append(before.Shown.ServedAs).OfType<string>().ToHashSet();
                gone.UnionWith(ids);
                deleted.AddRange(taken.Select(row => (row, (IReadOnlySet<string>)ids)));
                if (before.Left is { } left)
                {
                    shown.Add(left);
                    inPlaceOf[left.Id] = ids;
                }
            }
        }

        var storedSince = new HashSet<Guid>();
        if (gone.Count > 0)
        {
            var holders = await LegacyTreatmentTables.KeyedTableOf<TempBasal>().LiveByTreatmentKeyAsync(db, gone, ct);
            storedSince.UnionWith(holders.Select(RecordId).Except(shown.Select(RecordId)));
            shown.AddRange(holders);
        }

        List<FetchedRecord> written = [.. groups.SelectMany(g => g.Members), .. shown, .. deleted.Select(d => d.Row)];
        shown.AddRange(await PartnersAsync(db, written, ct));
        var doses = CorrelationsOf(written.Where(row => row.Record is Bolus or CarbIntake));
        if (doses.Count > 0)
        {
            foreach (var table in LegacyTreatmentTables.DosePartTables)
                shown.AddRange(await table.LiveByCorrelationAsync(db, doses, ct));
        }

        IReadOnlyList<FetchedRecord> goneParts = withGoneParts ? await GonePartsAsync(db, doses, ct) : [];
        shown = [.. shown.DistinctBy(RecordId)];
        // A Note or a part of a dose is served apart only since the record it was written with is gone.
        foreach (var part in shown.Where(row => row.Record is Note || LegacyTreatmentTables.IsPartOfDose(row.Record)))
        {
            var beside = deleted
                .Where(d => part.Record is Note note
                    ? IsNoteOf(note, d.Row.Record)
                    : d.Row.Record is Bolus or CarbIntake
                        && ((IV4Record)d.Row.Record).CorrelationId is { } id && id == ((IV4Record)part.Record).CorrelationId)
                .Select(d => d.Ids).FirstOrDefault();
            if (beside is not null)
                inPlaceOf.TryAdd(part.Id, beside);
        }

        var served = await ServedAsync(db, [.. shown.Select(row => new ChangedRow(row, Created: false))], started: none, ct);
        List<Treatment> treatments = [.. served.Select(c => c.Served).DistinctBy(t => t.Id)];
        // A temp basal is served under its legacy id, which a row stored since the delete can hold too.
        gone.ExceptWith(treatments.Where(t => t.RecordId is not { } record || !storedSince.Contains(record)).Select(t => t.Id!));
        var apart = treatments.Select(t => t.RecordId).ToHashSet();
        var carbsOfMeals = treatments.Select(t => t.CarbsRecordId).ToHashSet();
        var folded = shown
            .Where(row => !apart.Contains(row.Id) && (row.Record is Note || LegacyTreatmentTables.IsPartOfDose(row.Record) || carbsOfMeals.Contains(row.Id)))
            .Select(RecordId).ToHashSet();
        var doseParts = shown.Where(row => LegacyTreatmentTables.IsPartOfDose(row.Record) && ((IV4Record)row.Record).CorrelationId is not null)
            .ToLookup(row => ((IV4Record)row.Record).CorrelationId, RecordId);
        var withDose = shown.Where(row => row.Record is Bolus or CarbIntake && apart.Contains(row.Id))
            .SelectMany(dose => doseParts[((IV4Record)dose.Record).CorrelationId].Select(id => (Dose: dose.Id, Part: id)))
            .ToLookup(pair => pair.Dose, pair => pair.Part);
        var goneApart = deleted.Select(d => d.Row)
            .Where(row => row.Record is CarbIntake || LegacyTreatmentTables.IsPartOfDose(row.Record))
            .Concat(goneParts).SelectMany(row => new[] { Apart(row), Apart(row with { ServedAs = null }) })
            .DistinctBy(t => (t.RecordId, t.Id)).ToList();
        // The extended part of a dose can be a copy of a temp basal, whose legacy id a row stored since can hold too.
        var heldSince = goneApart.Count == 0
            ? []
            : (await LegacyTreatmentTables.KeyedTableOf<TempBasal>()
                .LiveByTreatmentKeyAsync(db, [.. goneApart.Select(t => t.Id!).Distinct()], ct)).Select(row => Apart(row).Id).ToHashSet();
        return new ServedByRows(treatments, RowsOf(groups), gone, inPlaceOf, folded, withDose)
        {
            CarbsApart = (await ServeAsync(db, [.. shown.Where(row => row.Record is CarbIntake && folded.Contains(row.Id))], ct))
                .ToDictionary(RecordId, Apart),
            GoneApart = [.. goneApart.Where(t => !heldSince.Contains(t.Id))],
        };

        // Clients hold a duplicate group under the id of the copy that names it. When copies of it were deleted at several
        // times, which one named it when clients were told is not known.
        static Treatment Apart(FetchedRecord row)
        {
            var treatment = row.Table.Project(row.Record, CarbFoodIndex.Empty);
            treatment.Id = row.ServedAs ?? treatment.Id;
            return treatment;
        }
    }

    /// <summary>
    /// The deleted carb intakes and parts of doses of <paramref name="correlations"/>, a duplicate group as clients held it.
    /// An upload stores the bolus of a meal first, so a delete can take the stored carbs before the upload comes to them.
    /// The upload then stores new ones, and the deleted ones are none of its rows.
    /// </summary>
    private static async Task<IReadOnlyList<FetchedRecord>> GonePartsAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> correlations, CancellationToken ct)
    {
        var gone = new List<FetchedRecord>();
        if (correlations.Count == 0)
            return gone;

        foreach (var table in LegacyTreatmentTables.CorrelatedTables.Where(table => table.Model != typeof(Bolus)))
        {
            Guid[] shown =
            [
                .. (await table.InWindowByCorrelationAsync(db, correlations, from: null, to: null, includeDeleted: true, ct))
                    .Where(row => row.Deleted).Select(RecordId),
            ];
            if (shown.Length == 0)
                continue;
            Guid[] deleted = [.. (await table.WithCopiesAsync(db, shown, ct)).Where(row => row.Deleted).Select(RecordId)];
            // A copy restored since the deleted ones were read is served in the document clients hold.
            foreach (var before in (await table.BeforeDeleteAsync(db, deleted, copies: new HashSet<Guid>(), ct)).Where(before => before.Left is null))
                gone.AddRange([before.Shown, .. before.Hidden]);
        }

        return gone;
    }

    /// <inheritdoc />
    /// <remarks>
    /// What was served before is built again from the deleted records and the live ones the write can change the
    /// treatment of: the record that leads a duplicate group now, the other half of a meal, a part of a dose
    /// (<see cref="LegacyTreatmentTables.IsPartOfDose"/>), which is a treatment of its own only while no dose holds its
    /// correlation, and a Note, which is one only while no other record holds its key. A record the write inserted was not
    /// served before, and one it resized was served by its amount then.
    /// </remarks>
    public async Task<ServedReshape> GetReshapedAsync(
        LinkedCopies write, IReadOnlySet<Guid> besideStored, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.LookUpPlannedForAsync(
            write.Deleted.Sum(ids => ids.Count()) + besideStored.Count + write.Resized.Count + write.Regrouped.Count,
            token => ReadReshapedAsync(db, write, besideStored, token), ct);
    }

    private async Task<ServedReshape> ReadReshapedAsync(
        NocturneDbContext db, LinkedCopies write, IReadOnlySet<Guid> besideStored, CancellationToken ct)
    {
        var inserted = write.Inserted.SelectMany(ids => ids).ToHashSet();
        var deletes = new List<RowBeforeDelete>();
        var left = new List<FetchedRecord>();
        foreach (var table in LegacyTreatmentTables.All)
        {
            Guid[] deleted = [.. write.Deleted[table.Model].Where(id => !inserted.Contains(id))];
            if (deleted.Length > 0)
                deletes.AddRange(await table.BeforeDeleteAsync(db, deleted, write.DeletedCopies, ct));
            Guid[] added = [.. write.Inserted[table.Model].Where(besideStored.Contains)];
            if (added.Length > 0)
                left.AddRange(await table.LiveByIdAsync(db, added, ct));
        }

        var regrouped = new List<FetchedRecord>();
        foreach (var ofModel in write.Regrouped.GroupBy(record => record.RecordType))
        {
            foreach (var table in LegacyTreatmentTables.All.Where(t => t.Model == ofModel.Key))
                regrouped.AddRange(await table.LiveByIdAsync(db, [.. ofModel.Select(record => record.Id)], ct));
        }

        if (deletes.Count + left.Count + write.Resized.Count + write.Regrouped.Count == 0)
            return ServedReshape.None;

        var shown = deletes.Select(d => d.Shown).ToList();
        left.AddRange(deletes.Select(d => d.Left).OfType<FetchedRecord>());
        List<FetchedRecord> beside = [.. regrouped];
        var meals = shown.Concat(left).Concat(regrouped).Concat(deletes.SelectMany(d => d.Hidden)).Where(r => r.Record is Bolus or CarbIntake || LegacyTreatmentTables.IsPartOfDose(r.Record))
            .Select(r => ((IV4Record)r.Record).CorrelationId).Concat(write.Resized.Select(r => r.CorrelationId))
            .Concat(write.Regrouped.Select(r => r.From))
            .OfType<Guid>().Distinct().ToList();
        if (meals.Count > 0)
        {
            foreach (var table in LegacyTreatmentTables.CorrelatedTables)
                beside.AddRange(await table.LiveByCorrelationAsync(db, meals, ct));
        }

        var keys = shown.Concat(left).Concat(beside).Select(r => LegacyTreatmentTables.ServedKey(r.Record)).OfType<string>().Distinct().ToList();
        if (keys.Count > 0)
            beside.AddRange(await LegacyTreatmentTables.KeyedTableOf<Note>().LiveByTreatmentKeyAsync(db, keys, ct));

        var newlyShown = left.Select(RecordId).Except(shown.Select(RecordId)).Concat(inserted).ToHashSet();
        List<FetchedRecord> before =
        [
            .. shown,
            .. await ServeAsync(
                db, [.. beside.Where(r => !newlyShown.Contains(r.Id) && shown.All(s => s.Id != r.Id)).DistinctBy(RecordId)], ct),
        ];
        var resized = write.Resized.ToDictionary(r => r.Id);
        var leftGroup = write.Regrouped.ToDictionary(r => r.Id, r => r.From);
        before =
        [
            .. before.Select(r => resized.TryGetValue(r.Id, out var was) ? r with { Record = was } : r)
                .Select(r => leftGroup.TryGetValue(r.Id, out var from) && r.Record is V4RecordBase moved ? r with { Record = moved.InGroup(from) } : r),
        ];
        var noteKeys = before.Select(r => (r.Record as Note)?.LegacyId).OfType<string>().Distinct().ToList();
        if (noteKeys.Count > 0)
        {
            var holders = before.Select(r => LegacyTreatmentTables.ServedKey(r.Record)).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var table in LegacyTreatmentTables.Lookups.Where(t => t.RecordType != nameof(Note)))
            {
                holders.UnionWith((await table.LiveByTreatmentKeyAsync(db, noteKeys, ct))
                    .Where(r => !newlyShown.Contains(r.Id))
                    .Select(r => LegacyTreatmentTables.ServedKey(r.Record)).OfType<string>());
            }

            before.RemoveAll(r => r.Record is Note { LegacyId: { } key } && holders.Contains(key));
        }

        var dosesBefore = before.Where(r => r.Record is Bolus or CarbIntake)
            .Select(r => ((IV4Record)r.Record).CorrelationId).OfType<Guid>().ToHashSet();
        List<FetchedRecord> partsBefore =
        [
            .. before.Where(r => LegacyTreatmentTables.IsPartOfDose(r.Record)
                && ((IV4Record)r.Record).CorrelationId is { } id && dosesBefore.Contains(id)),
        ];
        before.RemoveAll(partsBefore.Contains);

        List<FetchedRecord> now = [.. left.Concat(beside).DistinctBy(RecordId)];
        var after = await AssembleAsync(db, now, ct);
        var held = LegacyTreatmentTables.Assemble(before, CarbFoodIndex.Empty, parts: partsBefore);
        foreach (var row in before)
        {
            if (row.ServedAs is { } identity && held.Find(t => t.RecordId == row.Id) is { } treatment)
                treatment.Id = identity;
        }

        var heldAs = held.DistinctBy(t => t.Id).ToDictionary(t => t.Id!, t => (t.RecordId, t.CarbsRecordId));
        // The id clients hold a joined group under is unknown, unless the write deleted a record of it.
        var joined = write.Joined.SelectMany(ids => ids)
            .Except(deletes.Select(d => d.Left?.Id).OfType<Guid>()).ToHashSet();
        var unfilled = deletes.Where(d => d.Unfilled).Select(d => (Guid?)d.Shown.Id).ToHashSet();
        var changedGroups = regrouped.Select(r => ((IV4Record)r.Record).CorrelationId).Concat(leftGroup.Values).OfType<Guid>().ToHashSet();
        // Of the records a treatment is served from, only a part of a dose can move without changing which they are.
        var recalculated = regrouped.Where(r => LegacyTreatmentTables.IsPartOfDose(r.Record))
            .SelectMany(r => new[] { ((IV4Record)r.Record).CorrelationId, leftGroup[r.Id] }).OfType<Guid>().ToHashSet();
        var touched = now.Where(r => r.Record is IV4Record { CorrelationId: { } group } && changedGroups.Contains(group))
            .ToDictionary(RecordId, r => recalculated.Contains(((IV4Record)r.Record).CorrelationId!.Value));
        var changes = new List<ServedChange>();
        foreach (var treatment in after)
        {
            if (heldAs.TryGetValue(treatment.Id!, out var records))
            {
                var gives = false;
                var stamped = treatment.RecordId is { } led && touched.TryGetValue(led, out gives);
                if (gives || records != (treatment.RecordId, treatment.CarbsRecordId)
                    || IsResized(treatment.RecordId) || IsResized(treatment.CarbsRecordId)
                    || unfilled.Contains(treatment.RecordId) || unfilled.Contains(treatment.CarbsRecordId))
                    changes.Add(new ServedChange(treatment, Created: false));
                else if (stamped)
                    changes.Add(new ServedChange(treatment, Created: false) { OnlyStamped = true });
            }
            else if (treatment.RecordId is not { } lead || !joined.Contains(lead))
            {
                changes.Add(new ServedChange(treatment, Created: true));
            }
        }

        bool IsResized(Guid? id) => id is { } row && resized.ContainsKey(row);

        var served = after.Select(t => t.Id!).ToHashSet();
        List<Treatment> removed = [.. held.Where(t => !served.Contains(t.Id!)).DistinctBy(t => t.Id)];
        foreach (var treatment in removed)
            treatment.IsValid = false;
        return new ServedReshape(changes, removed, served);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetWithheldFromLoopsAsync(IReadOnlyCollection<Guid> rows, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await LoopRecords.WithheldAsync(db, rows, ct);
    }

    private static List<Guid> CorrelationsOf(IEnumerable<FetchedRecord> rows) =>
        [.. rows.Select(r => (r.Record as IV4Record)?.CorrelationId).OfType<Guid>().Distinct()];

    /// <summary>
    /// The live boluses and carb intakes reads show that share a group with one of <paramref name="rows"/>, and the
    /// Notes that are part of the treatment of one (<see cref="IsNoteOf"/>).
    /// </summary>
    private static async Task<List<FetchedRecord>> PartnersAsync(
        NocturneDbContext db, IEnumerable<FetchedRecord> rows, CancellationToken ct)
    {
        var partners = new List<FetchedRecord>();
        var written = rows.ToList();
        var correlationIds = CorrelationsOf(written);
        if (correlationIds.Count == 0)
            return partners;

        foreach (var table in LegacyTreatmentTables.MealTables)
            partners.AddRange(await table.LiveByCorrelationAsync(db, correlationIds, ct));
        partners.AddRange((await LegacyTreatmentTables.KeyedTableOf<Note>().LiveByCorrelationAsync(db, correlationIds, ct))
            .Where(note => written.Any(row => IsNoteOf((Note)note.Record, row.Record))));
        return partners;
    }

    /// <summary>
    /// Whether <paramref name="note"/> is served as part of <paramref name="record"/>. One that a member entered with a
    /// dose shares its group only: v1 and v3 clients hold it as a treatment of its own, whatever becomes of the dose.
    /// </summary>
    private static bool IsNoteOf(Note note, object record) =>
        note.LegacyId is { } key && LegacyIdCase.Stored(LegacyTreatmentTables.ServedKey(record)) == key;

    /// <summary>
    /// The treatment each of <paramref name="changed"/> is served as, with its meal's other half. One served
    /// under another row's treatment is new to a client only when that row is one of <paramref name="started"/>, those
    /// the write inserted into no stored group; a Note served as part of a record has none.
    /// </summary>
    private async Task<IReadOnlyList<ServedChange>> ServedAsync(
        NocturneDbContext db, IReadOnlyList<ChangedRow> changed, IReadOnlySet<Guid> started, CancellationToken ct)
    {
        var rows = changed.Select(c => c.Row).ToList();
        var meals = rows.Select(r => r.Record).Where(r => r is Bolus or CarbIntake)
            .Select(r => ((IV4Record)r).CorrelationId).OfType<Guid>().Distinct().ToList();
        if (meals.Count > 0)
        {
            foreach (var table in LegacyTreatmentTables.MealTables)
                rows.AddRange(await table.LiveByCorrelationAsync(db, meals, ct));
        }

        rows = [.. rows.DistinctBy(RecordId)];
        var boluses = rows.Select(r => r.Record).OfType<Bolus>().ToLookup(b => b.CorrelationId);
        var treatments = (await AssembleAsync(db, rows, ct))
            .Where(t => t.RecordId is not null)
            .DistinctBy(t => t.RecordId)
            .ToDictionary(t => t.RecordId!.Value);

        var served = new List<ServedChange>();
        foreach (var (row, created) in changed)
        {
            if (treatments.TryGetValue(row.Id, out var own))
                served.Add(new ServedChange(own, created));
            else if (row.Record is CarbIntake { CorrelationId: { } meal }
                     && LegacyTreatmentTables.MealHalf(boluses[meal]) is { } bolus
                     && treatments.TryGetValue(bolus.Id, out var mealBolus))
                served.Add(new ServedChange(mealBolus, Guid.TryParse(mealBolus.Id, out var id) && started.Contains(id)));
        }

        return served;
    }

    /// <inheritdoc />
    /// <remarks>Resolves an id as <see cref="GetProjectedStateSpanTreatmentAsync"/> does.</remarks>
    public async Task<string?> GetStateSpanTreatmentIdAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await FindStateSpanAsync(db, id, ct) is { } row ? ((StateSpanEntity)row.Record).LegacyId : null;
    }

    /// <inheritdoc />
    public async Task<bool> HoldsStateSpanTreatmentIdAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var forms = LegacyIdCase.LookupForms([id]);
        var spans = await LegacyTreatmentTables.StateSpanLookup.Rows(db)
            .Where(s => s.LegacyId != null && forms.Contains(s.LegacyId))
            .ToListAsync(ct);
        foreach (var table in LegacyTreatmentTables.StateSpanTables)
        {
            Guid[] stored = [.. table.Of(spans).Select(s => s.Id)];
            if (stored.Length > 0 && (await table.ReachedAsync(db, stored, ct)).Count > 0)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Span ids <see cref="GetStateSpanTreatmentIdsAsync"/> and <see cref="GetProjectedStateSpanTreatmentsAsync"/>
    /// read in one statement.
    /// </summary>
    internal const int SpanIdsPerStatement = 50;

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> GetStateSpanTreatmentIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return new Dictionary<string, string>();

        await using var db = await _contexts.CreateAsync(ct);
        var found = await FindStateSpansAsync(db, ids, ct, uploaded: true);
        return found.ToDictionary(f => f.Key, f => ((StateSpanEntity)f.Value.Record).LegacyId!, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, Treatment>> GetProjectedStateSpanTreatmentsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return new Dictionary<string, Treatment>();

        await using var db = await _contexts.CreateAsync(ct);
        var found = await FindStateSpansAsync(db, ids, ct);
        var projected = (await AssembleAsync(db, [.. found.Values.DistinctBy(RecordId)], ct))
            .ToDictionary(t => t.RecordId!.Value);
        return found.ToDictionary(f => f.Key, f => projected[RecordId(f.Value)], StringComparer.Ordinal);
    }

    /// <param name="db">The read's context.</param>
    /// <param name="ids">The ids to find.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <param name="uploaded">As <see cref="FindStateSpanAsync"/> takes it.</param>
    /// <remarks>
    /// Every statement matches exactly <see cref="SpanIdsPerStatement"/> ids, the last repeated to fill
    /// it, through <see cref="SpanIdBounds"/>, so every read has one shape whatever ids it is asked for.
    /// </remarks>
    private static async Task<Dictionary<string, FetchedRecord>> FindStateSpansAsync(
        NocturneDbContext db, IReadOnlyCollection<string> ids, CancellationToken ct, bool uploaded = false)
    {
        var found = new Dictionary<string, FetchedRecord>(StringComparer.Ordinal);
        var unresolved = ids.Distinct(StringComparer.Ordinal).ToList();
        var spans = new List<StateSpanEntity>();
        foreach (var chunk in unresolved.Chunk(SpanIdsPerStatement))
        {
            var bounds = chunk.Concat(Enumerable.Repeat(chunk[^1], SpanIdsPerStatement - chunk.Length))
                .Select(SpanIdBounds.Of);
            spans.AddRange(await LegacyTreatmentTables.StateSpanLookup.Named(db)
                .Where(SpanIdBounds.MatchingAny(bounds)).ToListAsync(ct));
        }

        foreach (var table in LegacyTreatmentTables.StateSpanTables)
        {
            var own = table.Of(spans).ToList();
            if (own.Count == 0)
                continue;

            var named = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var id in unresolved)
            {
                var bounds = SpanIdBounds.Of(id);
                if (own.Where(bounds.Matches)
                        .OrderBy(s => s.LegacyId == bounds.Id ? 0 : 1)
                        .ThenBy(s => s.Id.ToString("N"), StringComparer.Ordinal)
                        .FirstOrDefault() is { } span)
                    named[id] = span.Id;
            }

            var reached = uploaded
                ? await table.UploadedAsync(db, named.Values, ct)
                : await table.ReachedAsync(db, named.Values, ct);
            foreach (var (id, spanId) in named)
            {
                if (reached.TryGetValue(spanId, out var span))
                {
                    found[id] = table.Fetched(span);
                    unresolved.Remove(id);
                }
            }
        }

        return found;
    }

    /// <summary>
    /// The spans one id names, as <see cref="MatchingId"/> finds them, in one form for every kind of id:
    /// the span keyed to it, the uuids <see cref="Low"/> through <see cref="High"/>, and the original ids
    /// from <see cref="From"/> through <see cref="To"/>, each in the forms of
    /// <see cref="LegacyIdCase.LookupForms(string)"/>. A uuid names one uuid; an id that is neither names
    /// only the span keyed to it. <see cref="Matches"/> tests a span read back, whose key reads in its
    /// stored form, so only the lower-case bounds.
    /// </summary>
    private readonly record struct SpanIdBounds(
        string Id, string UpperId, Guid Low, Guid High, string From, string To, string UpperFrom, string UpperTo)
    {
        public static SpanIdBounds Of(string id)
        {
            var (lowerId, upperId) = Forms(id);
            if (Guid.TryParse(id, out var guid))
            {
                var (from, upperFrom) = Forms(guid.ToString());
                return new(lowerId, upperId, guid, guid, from, from, upperFrom, upperFrom);
            }

            if (MongoObjectId.TryGetGuidPrefixRange(id, out var low, out var high))
            {
                var (from, upperFrom) = Forms(low.ToString());
                var (to, upperTo) = Forms(high.ToString());
                return new(lowerId, upperId, low, high, from, to, upperFrom, upperTo);
            }

            return new(lowerId, upperId, Guid.Empty, Guid.Empty, lowerId, lowerId, upperId, upperId);
        }

        private static (string Lower, string Upper) Forms(string id) =>
            LegacyIdCase.LookupForms(id) is [var lower, var upper] ? (lower, upper) : (id, id);

        public bool Matches(StateSpanEntity span)
        {
            static bool Between(string? value, string from, string to) =>
                value is not null && string.CompareOrdinal(value, from) >= 0 && string.CompareOrdinal(value, to) <= 0;
            return span.LegacyId == Id
                || Between(span.Id.ToString(), Low.ToString(), High.ToString())
                || Between(span.LegacyId, From, To);
        }

        public static Expression<Func<StateSpanEntity, bool>> MatchingAny(IEnumerable<SpanIdBounds> bounds)
        {
            Expression<Func<StateSpanEntity, bool>> none = s => false;
            var row = none.Parameters[0];
            Expression? matches = null;
            foreach (var (id, upperId, low, high, from, to, upperFrom, upperTo) in bounds)
            {
                Expression<Func<StateSpanEntity, bool>> term = s => s.LegacyId == id
                    || s.LegacyId == upperId
                    || (s.Id >= low && s.Id <= high)
                    || (string.Compare(s.LegacyId, from) >= 0 && string.Compare(s.LegacyId, to) <= 0)
                    || (string.Compare(s.LegacyId, upperFrom) >= 0 && string.Compare(s.LegacyId, upperTo) <= 0);
                var body = ReplacingExpressionVisitor.Replace(term.Parameters[0], row, term.Body);
                matches = matches is null ? body : Expression.OrElse(matches, body);
            }

            return Expression.Lambda<Func<StateSpanEntity, bool>>(matches ?? none.Body, row);
        }
    }

    /// <summary>
    /// The span an id names, among every span of each served category, reached as
    /// <see cref="LegacyStateSpanTable.ReachedAsync"/> reaches it: the id of any live member of a duplicate
    /// group reaches the span the group is shown as, which an edit or delete then writes through. Records
    /// differ (<see cref="Nocturne.Infrastructure.Data.Services.Deduplication.DuplicateGroupServing.ServedPrimaryIdsAsync{TEntity}"/> redirects only a group's
    /// identity), because one batch of edits may name two members of one group, which must resolve to one
    /// span.
    /// </summary>
    /// <param name="db">The read's context.</param>
    /// <param name="id">The id to find.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <param name="uploaded">Whether to find the span an upload under the id wrote (<see cref="LegacyStateSpanTable.UploadedAsync"/>) instead.</param>
    private async Task<FetchedRecord?> FindStateSpanAsync(
        NocturneDbContext db, string id, CancellationToken ct, bool uploaded = false)
    {
        var bounds = SpanIdBounds.Of(id);
        var spans = await MatchingId(LegacyTreatmentTables.StateSpanLookup.Named(db), id).ToListAsync(ct);
        foreach (var table in LegacyTreatmentTables.StateSpanTables)
        {
            var span = table.Of(spans)
                .OrderBy(s => s.LegacyId == bounds.Id || s.LegacyId == bounds.UpperId ? 0 : 1)
                .ThenBy(s => s.Id)
                .FirstOrDefault();

            if (span is null)
                continue;

            var found = uploaded ? await table.UploadedAsync(db, [span.Id], ct) : await table.ReachedAsync(db, [span.Id], ct);
            if (found.TryGetValue(span.Id, out var reached))
                return table.Fetched(reached);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<LegacyWireIdLookups.KeyedRow?> GetSystemDeletedRowAsync(string id, CancellationToken ct = default)
    {
        var ranges = LegacyWireIdLookups.OwnIdRanges([id]);
        if (ranges.Count == 0)
            return null;

        await using var db = await _contexts.CreateAsync(ct);
        return await LegacyTreatmentTables.All
            .Select(table => table.SystemDeleted(db, ranges))
            .Aggregate(Queryable.Concat)
            .OrderBy(row => row.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc />
    /// <remarks>Resolves an id as <see cref="GetProjectedStateSpanTreatmentAsync"/> does.</remarks>
    public async Task<IReadOnlyList<StoredTombstone>> GetStateSpanTombstonesAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var table = db.Model.FindEntityType(typeof(StateSpanEntity))!.GetTableName()!;
        return await MatchingId(LegacyTreatmentTables.StateSpanLookup.Tombstones(db), id)
            .Select(s => new StoredTombstone(
                table, s.Id, null, EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty)))
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<long> CountProjectedTreatmentsAsync(
        DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        long count = 0;
        foreach (var table in LegacyTreatmentTables.All)
            count += await table.CountAsync(_repositories, db, from, to, _logger, ct);

        return count;
    }

    /// <summary>The records of one table a page of <see cref="CountMatchingTreatmentsAsync"/> reads.</summary>
    internal int CountPageSize { get; set; } = FindFilteredFetch.CountPageSize;

    /// <inheritdoc />
    /// <remarks>
    /// The window is cut into slices of whole milliseconds, newest first. A table that fills its page has more rows
    /// before the oldest it read, so the slice starts after that one, and the tables read after it read no further
    /// back. A meal is counted in the slice of its bolus, whatever slice its carbs are in
    /// (<see cref="AssembleSliceAsync"/>). Deleted records alone can differ from a read of the whole window: a Note or a
    /// span copy it leaves out beside another deleted record is counted when that record is in another slice.
    /// </remarks>
    public async Task<long> CountMatchingTreatmentsAsync(
        DateTime? from, DateTime? to, bool includeDeleted, Func<Treatment, bool> matches, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var count = 0L;
        var end = to;
        var limit = CountPageSize;

        while (true)
        {
            long? cut = null;
            var rows = new List<FetchedRecord>();
            foreach (var table in LegacyTreatmentTables.All)
            {
                var start = cut is { } before ? (before + 1).ToUtcDateTime() : from;
                var read = await FetchSafe(table, t => t.InRangeAsync(
                    _repositories, db, new LegacyTreatmentRange(start, end, limit, Descending: true, includeDeleted), ct));
                rows.AddRange(read);
                if (read.Count >= limit)
                    cut = read.Min(row => StartOf(row).ToMills());
            }

            if (cut is { } last)
            {
                rows.RemoveAll(row => StartOf(row).ToMills() <= last);
                if (rows.Count == 0)
                {
                    limit *= 2;
                    continue;
                }
            }

            var slice = (cut is { } after ? (after + 1).ToUtcDateTime() : from, end);
            var treatments = await AssembleSliceAsync(db, rows, slice, (from, to), includeDeleted, ct);
            count += treatments.LongCount(t => !(t.Mills <= cut) && !(t.Mills > end?.ToMills()) && matches(t));

            if (cut is not { } next)
                return count;
            end = FindFilteredFetch.LastInstantOf(next);
            limit = CountPageSize;
        }
    }

    /// <summary>
    /// The treatments of one <paramref name="slice"/> of a <paramref name="window"/>, <paramref name="rows"/>, as a read
    /// of the whole window serves them: with the bolus and the carbs of each of their correlations that are in the window
    /// but not in the slice. A treatment that starts outside the slice comes with them, for the caller to leave out.
    /// </summary>
    private async Task<List<Treatment>> AssembleSliceAsync(
        NocturneDbContext db, List<FetchedRecord> rows, (DateTime? From, DateTime? To) slice,
        (DateTime? From, DateTime? To) window, bool includeDeleted, CancellationToken ct)
    {
        var correlations = rows
            .Where(r => r.Record is Bolus or CarbIntake || LegacyTreatmentTables.IsPartOfDose(r.Record))
            .Select(r => ((IV4Record)r.Record).CorrelationId)
            .OfType<Guid>()
            .ToHashSet();
        await AddRowsOfHiddenPrimariesAsync(db, rows, correlations, slice, window, ct);
        if (correlations.Count > 0)
        {
            var seen = rows.Select(RecordId).ToHashSet();
            foreach (var table in LegacyTreatmentTables.MealTables)
            {
                var correlated = await LegacyTreatmentTables.GuardedAsync(
                    table, _logger, () => table.InWindowByCorrelationAsync(db, correlations, window.From, window.To, includeDeleted, ct), []);
                rows.AddRange(correlated.Where(row => seen.Add(RecordId(row))));
            }
        }

        return await AssembleAsync(db, rows, ct);
    }

    private static IQueryable<StateSpanEntity> MatchingId(IQueryable<StateSpanEntity> rows, string id) =>
        rows.Where(SpanIdBounds.MatchingAny([SpanIdBounds.Of(id)]));

    /// <summary>
    /// Reads every record type through <paramref name="fetch"/>. Types are read sequentially: they
    /// share the caller's context, which is not thread-safe, so they cannot be run concurrently via
    /// <see cref="Task.WhenAll(Task[])"/>. A type whose read fails contributes nothing rather than
    /// failing the whole page.
    /// </summary>
    private async Task<List<FetchedRecord>> FetchAsync(
        Func<ILegacyTreatmentTable, Task<IReadOnlyList<FetchedRecord>>> fetch
    )
    {
        var rows = new List<FetchedRecord>();
        foreach (var table in LegacyTreatmentTables.All)
            rows.AddRange(await FetchSafe(table, fetch));

        return rows;
    }

    /// <summary>
    /// Assembles a page, serving the Note a record's treatment wrote beside it as part of that record
    /// (<see cref="LegacyTreatmentTables.NotesServedWithAnotherRecord"/>), stamped no older than the
    /// Note's row, deleted or not, so a conditional read sees an edit of the notes alone.
    /// </summary>
    /// <param name="db">
    /// The read's context, on which the records holding the page's Notes and the Notes those records
    /// wrote are read.
    /// </param>
    /// <param name="rows">The fetched rows of the page, deleted ones included.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <param name="historyCursor">
    /// The newest row stamp of a history page, or null for any other read. A history page also serves:
    /// the records holding a Note on it that the page does not, since editing only the notes moves the
    /// Note's row alone; a held Note as a tombstone under its own id, which a client that synced it as
    /// a treatment of its own before it was served as part of its record still holds; and the live
    /// Note of a record deleted on the page that leaves no other, which a search now serves apart. No
    /// row is stamped above <paramref name="historyCursor"/>, so the client's cursor stays where the
    /// page put it.
    /// </param>
    /// <param name="pairedWithin">
    /// When set, a meal pairs only rows that share this key, as separate reads of each key would.
    /// </param>
    /// <param name="alone">Whether a part of a dose of the page's correlations is left out unless the page holds it.</param>
    /// <param name="asStored">Whether a record of a duplicate group is assembled as itself, and not as its group is served.</param>
    private async Task<List<Treatment>> AssembleAsync(
        NocturneDbContext db,
        IReadOnlyList<FetchedRecord> rows, CancellationToken ct,
        DateTime? historyCursor = null,
        Func<FetchedRecord, DateTime>? pairedWithin = null,
        bool alone = false,
        bool asStored = false
    )
    {
        if (!asStored)
            rows = await ServeAsync(db, rows, ct);
        var folded = new Dictionary<string, string>(StringComparer.Ordinal);
        var noteKeys = rows
            .Select(r => r.Record)
            .OfType<Note>()
            .Select(n => n.LegacyId)
            .OfType<string>()
            .Distinct()
            .ToList();
        if (noteKeys.Count > 0)
        {
            var onPage = rows
                .Select(r => LegacyTreatmentTables.ServedKey(r.Record))
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            var holders = new List<FetchedRecord>();
            foreach (var table in LegacyTreatmentTables.Lookups.Where(t => t.RecordType != nameof(Note)))
                holders.AddRange(await FetchSafe(table, t => t.LiveByTreatmentKeyAsync(db, noteKeys, ct)));
            var live = holders
                .Select(r => LegacyTreatmentTables.ServedKey(r.Record))
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);

            // A span or activation served its treatment's Note before records did, so no client
            // holds that Note apart.
            var heldByRecords = holders
                .Concat(rows.Where(r => r.Deleted))
                .Where(r => r.Record is not (Note or StateSpanEntity or ProfileActivation))
                .Select(r => LegacyTreatmentTables.ServedKey(r.Record))
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);

            bool Held(FetchedRecord row) =>
                row.Record is Note { LegacyId: { } key } && (live.Contains(key) || (row.Deleted && onPage.Contains(key)));

            if (historyCursor is null)
            {
                rows = rows.Where(r => !Held(r)).ToList();
            }
            else
            {
                var seen = rows.Select(RecordId).ToHashSet();
                var kept = rows
                    .Where(r => !Held(r) || heldByRecords.Contains(((Note)r.Record).LegacyId!))
                    .ToList();
                foreach (var note in kept.Where(Held))
                    folded[RecordId(note).ToString()] = TreatmentTypes.Note;
                rows =
                [
                    .. kept.Select(r => Held(r) ? r with { Deleted = true } : r),
                    .. holders.Where(h => seen.Add(RecordId(h))),
                ];
            }
        }

        if (historyCursor is not null)
            rows = await WithNotesOfDeletedRecordsAsync(db, rows, ct);

        var parts = await PartsBesideAsync(db, rows, ct);
        if (alone)
        {
            var given = rows.Select(RecordId).ToHashSet();
            parts = new PageParts(
                [.. parts.Stored.Where(p => given.Contains(p.Id))],
                rows.Where(r => r.Record is Bolus or CarbIntake).Select(r => ((IV4Record)r.Record).CorrelationId).OfType<Guid>().ToHashSet(),
                parts.DeletedOnPage,
                parts.CarbsTakenAway);
        }

        if (parts.Stored.Count > 0)
        {
            rows = historyCursor is null
                ? rows.Where(r => !parts.Holds(r)).ToList()
                : await WithPartsMovedAsync(db, rows, parts, ct);
            foreach (var part in rows.Where(parts.Holds))
                folded[RecordId(part).ToString()] =
                    part.Record is BolusCalculation ? TreatmentTypes.BolusWizard : TreatmentTypes.ComboBolus;
        }

        var keys = rows
            .Select(r => LegacyTreatmentTables.ServedKey(r.Record))
            .OfType<string>()
            .Distinct()
            .ToList();
        Dictionary<string, NoteBeside>? notes = null;
        Dictionary<string, NoteBeside>? deletedNotes = null;
        Dictionary<string, DateTime> noteStamps = [];
        if (keys.Count > 0)
        {
            var forms = LegacyIdCase.LookupForms(keys);
            var written = await db.Notes.IncludingDeleted().AsNoTracking()
                .Where(n => n.LegacyId != null && forms.Contains(n.LegacyId))
                .OrderBy(n => n.Id)
                .Select(n => new { Key = n.LegacyId!, Served = new NoteBeside(n.Text, n.IsAnnouncement), Live = n.DeletedAt == null, n.SysUpdatedAt })
                .ToListAsync(ct);
            notes = written
                .Where(n => n.Live)
                .GroupBy(n => n.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Served, StringComparer.Ordinal);
            if (historyCursor is null)
                deletedNotes = written
                    .Where(n => !n.Live)
                    .GroupBy(n => n.Key, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First().Served, StringComparer.Ordinal);
            noteStamps = written
                .GroupBy(n => n.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Max(n => n.SysUpdatedAt), StringComparer.Ordinal);
        }

        rows = rows.Select(r => r with { Modified = StampOf(r) }).ToList();

        DateTime StampOf(FetchedRecord row)
        {
            var stamp = row.Modified;
            if (row.Record is not Note
                && LegacyTreatmentTables.ServedKey(row.Record) is { } key
                && noteStamps.TryGetValue(key, out var noteStamp)
                && noteStamp > stamp)
                stamp = noteStamp;
            if (parts.StampBeside(row.Record) is { } partStamp)
                stamp = TimeBounds.Later(stamp, partStamp);
            return TimeBounds.Earlier(stamp, historyCursor);
        }

        // Only therapy settings hold a scheduled rate, and no share is given those
        if (db.IsShareContext)
        {
            foreach (var temp in rows.Select(r => r.Record).OfType<TempBasal>())
                temp.ScheduledRate = null;
        }

        var foods = await LoadCarbFoodsAsync(rows, ct);
        var sites = await LoadSitesAsync(rows, ct);
        var treatments = pairedWithin is null
            ? LegacyTreatmentTables.Assemble(rows, foods, notes, deletedNotes, sites, parts.Stored, parts.CarbsTakenAway)
            : [.. rows.GroupBy(pairedWithin).SelectMany(group => LegacyTreatmentTables.Assemble([.. group], foods, notes, deletedNotes, sites, parts.Stored, parts.CarbsTakenAway))];
        if (folded.Count > 0)
            treatments = [.. treatments.Select(t => t.Id is { } id && folded.TryGetValue(id, out var eventType) ? BareTombstone(t, eventType) : t)];
        if (historyCursor is not null)
            treatments.AddRange(TombstonesOfMealCarbs(rows, treatments));

        var servedAs = new Dictionary<Guid, string>();
        foreach (var row in rows)
        {
            if (row.ServedAs is { } identity && row.Record switch { IV4Record r => r.Id, StateSpanEntity span => span.Id, _ => (Guid?)null } is { } recordId)
                servedAs[recordId] = identity;
        }

        foreach (var treatment in treatments)
        {
            if (treatment.RecordId is { } recordId && servedAs.TryGetValue(recordId, out var identity))
                treatment.Id = identity;
        }

        return treatments;
    }

    /// <summary>The parts of doses (<see cref="LegacyTreatmentTables.IsPartOfDose"/>) stored in the correlations of a page, deleted ones included, and which of them a dose holds.</summary>
    /// <param name="Stored">The parts.</param>
    /// <param name="Held">The correlations that hold a live dose.</param>
    /// <param name="DeletedOnPage">The correlations of the page's deleted doses.</param>
    /// <param name="CarbsTakenAway">The correlations of the carbs a person deleted (<see cref="LegacyTreatmentTables.CorrelationsOfCarbsTakenAway"/>).</param>
    private sealed record PageParts(
        IReadOnlyList<FetchedRecord> Stored, IReadOnlySet<Guid> Held, IReadOnlySet<Guid> DeletedOnPage, IReadOnlySet<Guid> CarbsTakenAway)
    {
        private readonly Dictionary<Guid, DateTime> _stamps = Stored
            .GroupBy(c => ((IV4Record)c.Record).CorrelationId!.Value)
            .ToDictionary(g => g.Key, g => g.Max(c => c.Modified));

        /// <summary>Whether the row is served as part of a dose, or was until both were deleted.</summary>
        public bool Holds(FetchedRecord row) =>
            LegacyTreatmentTables.IsPartOfDose(row.Record) && ((IV4Record)row.Record).CorrelationId is { } correlationId
            && (Held.Contains(correlationId) || (row.Deleted && DeletedOnPage.Contains(correlationId)));

        /// <summary>When a part served with the dose last changed.</summary>
        public DateTime? StampBeside(object record) =>
            record is Bolus or CarbIntake && ((IV4Record)record).CorrelationId is { } correlationId
            && _stamps.TryGetValue(correlationId, out var stamp)
                ? stamp
                : null;
    }

    private static async Task<PageParts> PartsBesideAsync(
        NocturneDbContext db, IReadOnlyList<FetchedRecord> rows, CancellationToken ct)
    {
        var correlations = rows.Where(r => r.Record is Bolus or CarbIntake || LegacyTreatmentTables.IsPartOfDose(r.Record))
            .Select(r => ((IV4Record)r.Record).CorrelationId).OfType<Guid>().Distinct().Select(id => (Guid?)id).ToList();
        if (correlations.Count == 0)
            return new PageParts([], new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>());

        return await db.LookUpPlannedForAsync(correlations.Count, async token =>
        {
            var calculations = await db.BolusCalculations.IncludingDeleted().AsNoTracking()
                .Where(c => correlations.Contains(c.CorrelationId))
                .ToListAsync(token);
            var extended = await db.TempBasals.IncludingDeleted().AsNoTracking()
                .Where(TempBasalRepository.IsExtendedBolus)
                .Where(t => correlations.Contains(t.CorrelationId))
                .ToListAsync(token);
            var correlated = calculations.Select(c => c.CorrelationId).Concat(extended.Select(t => t.CorrelationId)).Distinct().ToList();
            var held = correlated.Count == 0
                ? []
                : await LegacyTreatmentTables.CorrelationsOfDoses(db).Where(id => correlated.Contains(id)).Distinct().ToListAsync(token);
            List<Guid?> apart = [.. calculations.Select(c => c.CorrelationId).Except(held)];
            var takenAway = apart.Count == 0
                ? []
                : await LegacyTreatmentTables.CorrelationsOfCarbsTakenAway(db).Where(id => apart.Contains(id)).Distinct().ToListAsync(token);
            return new PageParts(
                [
                    .. calculations.Select(c => new FetchedRecord(
                        LegacyTreatmentTables.KeyedTableOf<BolusCalculation>(), BolusCalculationMapper.ToDomainModel(c),
                        c.Id, c.SysCreatedAt, c.SysUpdatedAt, c.DeletedAt is not null)),
                    .. extended.Select(t => new FetchedRecord(
                        LegacyTreatmentTables.KeyedTableOf<TempBasal>(), TempBasalMapper.ToDomainModel(t),
                        t.Id, t.SysCreatedAt, t.SysUpdatedAt, t.DeletedAt is not null)),
                ],
                held.OfType<Guid>().ToHashSet(),
                rows.Where(r => r.Deleted && r.Record is Bolus or CarbIntake)
                    .Select(r => ((IV4Record)r.Record).CorrelationId).OfType<Guid>().ToHashSet(),
                takenAway.OfType<Guid>().ToHashSet());
        }, ct);
    }

    /// <summary>
    /// A history page with what a change of a part or of its dose alone changes of the treatments reads serve.
    /// A part a dose holds is a tombstone under its own id, which a client that synced it while it was served apart
    /// still holds, and comes with its dose whichever of the two rows moved: restoring the dose moves the dose's row
    /// alone, and editing the part the part's. A part whose dose was deleted on the page is served apart from then on, stamped with that delete.
    /// </summary>
    private async Task<IReadOnlyList<FetchedRecord>> WithPartsMovedAsync(
        NocturneDbContext db, IReadOnlyList<FetchedRecord> rows, PageParts parts, CancellationToken ct)
    {
        List<FetchedRecord> page = [.. rows.Select(r => parts.Holds(r) ? r with { Deleted = true } : r)];
        var seen = page.Select(RecordId).ToHashSet();

        var moved = rows.Where(r => parts.Holds(r) && parts.Held.Contains(CorrelationOf(r)))
            .Select(CorrelationOf).Distinct().ToList();
        if (moved.Count > 0)
        {
            foreach (var table in LegacyTreatmentTables.MealTables)
                page.AddRange((await FetchSafe(table, t => t.LiveByCorrelationAsync(db, moved, ct))).Where(r => seen.Add(RecordId(r))));
        }

        var doses = page.Where(r => !r.Deleted && r.Record is (Bolus or CarbIntake) and IV4Record { CorrelationId: not null })
            .GroupBy(CorrelationOf)
            .ToDictionary(g => g.Key, g => g.Max(r => r.Modified));
        page.AddRange(parts.Stored
            .Where(c => !c.Deleted && doses.ContainsKey(CorrelationOf(c)) && seen.Add(RecordId(c)))
            .Select(c => c with { Deleted = true, Modified = doses[CorrelationOf(c)] }));

        var deletes = rows.Where(r => r.Deleted && r.Record is (Bolus or CarbIntake) and IV4Record { CorrelationId: not null })
            .GroupBy(CorrelationOf)
            .ToDictionary(g => g.Key, g => g.Max(r => r.Modified));
        page.AddRange(parts.Stored
            .Where(c => !c.Deleted && !parts.Holds(c) && deletes.ContainsKey(CorrelationOf(c)) && seen.Add(RecordId(c)))
            .Select(c => c with { Modified = TimeBounds.Later(c.Modified, deletes[CorrelationOf(c)]) }));
        return page;

        static Guid CorrelationOf(FetchedRecord row) => ((IV4Record)row.Record).CorrelationId!.Value;
    }

    /// <summary>
    /// <paramref name="rows"/> as v1 and v3 serve them (<see cref="ILegacyTreatmentTable.ServeAsync"/>),
    /// in their order, each duplicate group once.
    /// </summary>
    private static async Task<IReadOnlyList<FetchedRecord>> ServeAsync(
        NocturneDbContext db, IReadOnlyList<FetchedRecord> rows, CancellationToken ct)
    {
        var served = new FetchedRecord?[rows.Count];
        foreach (var table in rows.Select(r => r.Table).Distinct())
        {
            int[] at = [.. Enumerable.Range(0, rows.Count).Where(i => rows[i].Table == table)];
            var result = await table.ServeAsync(db, [.. at.Select(i => rows[i])], ct);
            for (var k = 0; k < at.Length; k++)
                served[at[k]] = result[k];
        }

        return [.. served.Where(r => r.HasValue).Select(r => r!.Value)];
    }

    /// <summary>
    /// A tombstone for each carb intake of a history page that is served as part of a meal, or was until both were
    /// deleted. Reads may have served it under its own id before, because its bolus was added later or was a hidden copy,
    /// or because other carbs were the half of the meal, and the rows no longer say so. One a client never held is a
    /// delete it ignores.
    /// </summary>
    private static List<Treatment> TombstonesOfMealCarbs(IReadOnlyList<FetchedRecord> rows, IReadOnlyList<Treatment> treatments)
    {
        var carbs = LegacyTreatmentTables.MealsOf(rows).Select(m => m.Carbs.Record.Id).ToHashSet();
        var ids = treatments.Select(t => t.Id).ToHashSet();
        var tombstones = new List<Treatment>();
        foreach (var row in rows.Where(r => carbs.Contains(r.Id)))
        {
            var tombstone = ApartTombstone(row);
            if (!ids.Contains(tombstone.Id))
                tombstones.Add(tombstone);
        }

        return tombstones;
    }

    /// <summary>A tombstone of <paramref name="carbs"/> as the Carb Correction they were while they were served apart.</summary>
    private static Treatment ApartTombstone(FetchedRecord carbs)
    {
        var tombstone = BareTombstone(
            LegacyTreatmentTables.Assemble([carbs with { Deleted = true }], CarbFoodIndex.Empty)[0], TreatmentTypes.CarbCorrection);
        tombstone.Id = carbs.ServedAs ?? tombstone.Id;
        tombstone.RecordId = carbs.Id;
        return tombstone;
    }

    /// <summary>
    /// A tombstone of <paramref name="part"/>, a record served as part of another, with its identity and deletion
    /// alone: its uploaded event type and sync identifier are its treatment's, and a client matching on those would
    /// take it for the record that is still served.
    /// </summary>
    private static Treatment BareTombstone(Treatment part, string eventType) => new()
    {
        Id = part.Id,
        EventType = eventType,
        Mills = part.Mills,
        SrvCreated = part.SrvCreated,
        SrvModified = part.SrvModified,
        IsValid = false,
    };

    /// <summary>
    /// Adds the live Notes of the records deleted on a history page whose treatment keeps no other
    /// live record, stamped with that delete: a search serves such a Note as a treatment of its own,
    /// and its row did not move.
    /// </summary>
    private async Task<IReadOnlyList<FetchedRecord>> WithNotesOfDeletedRecordsAsync(
        NocturneDbContext db, IReadOnlyList<FetchedRecord> rows, CancellationToken ct)
    {
        var deletes = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var row in rows.Where(r => r.Deleted && r.Record is not Note))
        {
            if (LegacyTreatmentTables.ServedKey(row.Record) is not { } key)
                continue;
            if (!deletes.TryGetValue(key, out var stamp) || row.Modified > stamp)
                deletes[key] = row.Modified;
        }

        foreach (var row in rows.Where(r => !r.Deleted && r.Record is not Note))
        {
            if (LegacyTreatmentTables.ServedKey(row.Record) is { } key)
                deletes.Remove(key);
        }

        if (deletes.Count == 0)
            return rows;

        var keys = deletes.Keys.ToList();
        foreach (var table in LegacyTreatmentTables.Lookups.Where(t => t.RecordType != nameof(Note)))
        {
            foreach (var holder in await FetchSafe(table, t => t.LiveByTreatmentKeyAsync(db, keys, ct)))
            {
                if (LegacyTreatmentTables.ServedKey(holder.Record) is { } key)
                    deletes.Remove(key);
            }
        }

        if (deletes.Count == 0)
            return rows;

        var noteTable = LegacyTreatmentTables.All.Single(t => t.RecordType == nameof(Note));
        var seen = rows.Select(RecordId).ToHashSet();
        var notes = (await FetchSafe(noteTable, t => t.LiveByTreatmentKeyAsync(db, deletes.Keys, ct)))
            .Where(n => seen.Add(RecordId(n)))
            .Select(n => n with { Modified = deletes[((Note)n.Record).LegacyId!] });
        return [.. rows, .. notes];
    }

    private async Task<CarbFoodIndex> LoadCarbFoodsAsync(
        IReadOnlyList<FetchedRecord> rows,
        CancellationToken ct
    )
    {
        var carbIntakeIds = rows
            .Select(r => r.Record)
            .OfType<CarbIntake>()
            .Select(c => c.Id)
            .ToList();

        return carbIntakeIds.Count == 0
            ? CarbFoodIndex.Empty
            : new CarbFoodIndex(await _treatmentFoodService.GetByCarbIntakeIdsAsync(carbIntakeIds, ct));
    }

    /// <summary>The live placement of each device event on the page, read in one query.</summary>
    private async Task<IReadOnlyDictionary<Guid, SiteState>> LoadSitesAsync(
        IReadOnlyList<FetchedRecord> rows,
        CancellationToken ct
    )
    {
        var deviceEventIds = rows.Select(r => r.Record).OfType<DeviceEvent>().Select(e => e.Id).ToList();
        return (await _repositories.SitePlacements.GetLiveByDeviceEventIdsAsync(deviceEventIds, ct))
            .ToDictionary(p => p.DeviceEventId!.Value, SiteState.Of);
    }

    /// <inheritdoc cref="LegacyTreatmentTables.GuardedAsync"/>
    private Task<IReadOnlyList<FetchedRecord>> FetchSafe<TTable>(
        TTable table,
        Func<TTable, Task<IReadOnlyList<FetchedRecord>>> fetch
    ) where TTable : ILegacyTreatmentLookup => LegacyTreatmentTables.GuardedAsync(table, _logger, () => fetch(table), []);
}
