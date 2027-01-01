using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// PostgreSQL repository for connector food entry operations
/// </summary>
public class ConnectorFoodEntryRepository : IConnectorFoodEntryRepository
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly ILogger<ConnectorFoodEntryRepository> _logger;
    private readonly IRecordChangePublisher? _changes;
    private readonly TimeProvider _time;

    /// <inheritdoc cref="IConnectorFoodEntryRepository" />
    public ConnectorFoodEntryRepository(
        INocturneDbContextFactory contexts,
        ILogger<ConnectorFoodEntryRepository> logger,
        TimeProvider time,
        IRecordChangePublisher? changes = null)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _changes = changes;
        _time = time;
    }

    /// <inheritdoc />
    public async Task<ConnectorFoodEntry?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entity = await db.ConnectorFoodEntries
            .Include(e => e.Food)
            .FirstOrDefaultAsync(e => e.Id == id, ct);

        return entity != null ? MapToDomain(entity) : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConnectorFoodEntry>> GetPendingInTimeRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entities = await db.ConnectorFoodEntries
            .Include(e => e.Food)
            .Where(e => e.Status == ConnectorFoodEntryStatus.Pending)
            .Where(e => e.ConsumedAt >= from && e.ConsumedAt <= to)
            .OrderBy(e => e.ConsumedAt)
            .ToListAsync(ct);

        return entities.Select(MapToDomain).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConnectorFoodEntry>> GetUnlinkedWithoutCarbsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entities = await db.ConnectorFoodEntries
            .AsNoTracking()
            .Include(e => e.Food)
            .Where(e => e.Carbs == null || e.Carbs == 0)
            .Where(e => e.Status == ConnectorFoodEntryStatus.Pending
                        || e.Status == ConnectorFoodEntryStatus.Standalone
                        || (e.Status == ConnectorFoodEntryStatus.Matched
                            && e.Carbs == null
                            && !db.TreatmentFoods.Any(line => line.Id == e.Id
                                && db.CarbIntakes.Any(c => c.Id == line.CarbIntakeId && c.Carbs > 0))))
            .Where(e => e.ConsumedAt >= from && e.ConsumedAt <= to)
            .OrderBy(e => e.ConsumedAt)
            .ThenBy(e => e.Id)
            .ToListAsync(ct);

        return entities.Select(MapToDomain).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConnectorFoodEntry>> GetByIdsAsync(
        IEnumerable<Guid> ids,
        CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var idList = ids.ToList();
        var entities = await db.ReadPlannedForAsync(idList.Count, token => db.ConnectorFoodEntries
            .Include(e => e.Food)
            .Where(e => idList.Contains(e.Id))
            .ToListAsync(token), ct);

        return entities.Select(MapToDomain).ToList();
    }

    /// <inheritdoc />
    public async Task<DismissMatchOutcome> DismissAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var now = _time.GetUtcNow();

        var dismissed = await db.ConnectorFoodEntries
            .Where(e => e.Id == id && e.Status == ConnectorFoodEntryStatus.Pending)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(e => e.Status, ConnectorFoodEntryStatus.Standalone)
                    .SetProperty(e => e.ResolvedAt, now)
                    .SetProperty(e => e.SysUpdatedAt, now.UtcDateTime),
                ct);

        if (dismissed == 1)
        {
            return DismissMatchOutcome.Dismissed;
        }

        var stored = await db.ConnectorFoodEntries
            .AsNoTracking()
            .Where(e => e.Id == id)
            .Select(e => (ConnectorFoodEntryStatus?)e.Status)
            .FirstOrDefaultAsync(ct);

        return stored switch
        {
            null => DismissMatchOutcome.NotFound,
            ConnectorFoodEntryStatus.Standalone => DismissMatchOutcome.AlreadyDismissed,
            _ => DismissMatchOutcome.AlreadyResolved,
        };
    }

    /// <inheritdoc />
    public async Task<AcceptMatchOutcome> AcceptMatchAsync(
        Guid foodEntryId,
        TreatmentFood treatmentFood,
        CancellationToken ct = default)
    {
        if (treatmentFood.Id == Guid.Empty)
        {
            throw new ArgumentException("The row to write needs an id.", nameof(treatmentFood));
        }

        await using var unit = await DbUnitOfWork.OpenAsync(_contexts, ct);
        var db = unit.Context;
        var breakdowns = new TreatmentFoodRepository(unit);

        var outcome = await unit.CommitJudgedByCommitAsync(
            async token =>
            {
                var now = _time.GetUtcNow();
                var claimed = await db.ConnectorFoodEntries
                    .Where(e => e.Id == foodEntryId && e.Status == ConnectorFoodEntryStatus.Pending)
                    .ExecuteUpdateAsync(
                        s => s
                            .SetProperty(e => e.Status, ConnectorFoodEntryStatus.Matched)
                            .SetProperty(e => e.MatchedCarbIntakeId, treatmentFood.CarbIntakeId)
                            .SetProperty(e => e.ResolvedAt, now)
                            .SetProperty(e => e.SysUpdatedAt, now.UtcDateTime),
                        token);

                if (claimed == 1)
                {
                    // The line keeps the id of the entry, so one left from an earlier match must go first.
                    await db.TreatmentFoods.PurgeAsync(line => line.Id == treatmentFood.Id, token);
                    await breakdowns.CreateAsync(treatmentFood, token);
                    return AcceptMatchOutcome.Linked;
                }

                var stored = await db.ConnectorFoodEntries
                    .AsNoTracking()
                    .Where(e => e.Id == foodEntryId)
                    .Select(e => new { e.Status, e.MatchedCarbIntakeId })
                    .FirstOrDefaultAsync(token);

                return stored switch
                {
                    null => AcceptMatchOutcome.NotFound,
                    { Status: ConnectorFoodEntryStatus.Matched } when stored.MatchedCarbIntakeId == treatmentFood.CarbIntakeId =>
                        AcceptMatchOutcome.AlreadyLinked,
                    _ => AcceptMatchOutcome.AlreadyResolved,
                };
            },
            standsWithoutCheck: result => result != AcceptMatchOutcome.Linked,
            ct: ct);

        if (outcome == AcceptMatchOutcome.Linked)
            await _changes.PublishWrittenAsync([typeof(TreatmentFood)]);

        return outcome;
    }

    /// <inheritdoc />
    public async Task<ConnectorFoodEntryUpsert> UpsertAsync(
        IReadOnlyList<ConnectorFoodEntryImport> imports,
        CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var results = new List<(ConnectorFoodEntryEntity Entry, FoodEntity? Food)>(imports.Count);
        var unannounced = new HashSet<Guid>();
        var purgedMatches = new List<(ConnectorFoodEntryEntity Entry, decimal? Carbs)>();
        var otherSizes = new List<(ConnectorFoodEntryEntity Entry, FoodEntity Food, ConnectorFoodEntryImport Import)>();

        // Matching sees an entry only when there is something new to match on: created, restored
        // from a withdrawal, its consumed time moved, or its carbs became known or unknown. Connectors re-read their whole lookback
        // window every cycle, so handing over every still-pending row re-matches and re-notifies
        // all of them every cycle.
        var idsForMatching = new HashSet<Guid>();
        var recorrected = new HashSet<Guid>();

        var measured = new Dictionary<Guid, ConnectorFoodEntryEntity>();

        var batchFoodCache = new Dictionary<string, FoodEntity>(StringComparer.OrdinalIgnoreCase);
        var batchEntryKeys = new HashSet<(string ConnectorSource, string ExternalEntryId)>();

        var stored = await ReadStoredAsync(db, imports, ct);
        var formerRows = await FormerRowsAsync(db, imports, stored, ct);

        foreach (var import in imports)
        {
            if (string.IsNullOrWhiteSpace(import.ConnectorSource))
            {
                _logger.LogWarning("Skipping connector food import with missing connector source");
                continue;
            }

            if (string.IsNullOrWhiteSpace(import.ExternalEntryId))
            {
                _logger.LogWarning("Skipping connector food import with missing external entry id");
                continue;
            }

            var connectorSource = import.ConnectorSource.Trim();
            var externalEntryId = import.ExternalEntryId.Trim();
            var externalFoodId = import.ExternalFoodId?.Trim() ?? string.Empty;

            // The lookup below cannot see an entry this batch has added but not saved, so a second
            // import of one key would insert a second row. The first import's values stand, as a
            // caller that keys its own records by entry id keeps the first it sees.
            if (!batchEntryKeys.Add((connectorSource, externalEntryId))
                || import.UnmeasuredEntryIds.Append(externalEntryId)
                    .Any(id => stored.HeldEntries.Contains(ExternalKey(connectorSource, id))))
            {
                continue;
            }

            var entryEntity = stored.Entries.GetValueOrDefault((connectorSource, externalEntryId))
                ?? formerRows.GetValueOrDefault(import)
                ?? TakeUnmeasured(stored, import, connectorSource, externalEntryId);
            if (entryEntity is null && IsKeptOutByFormerId(import, stored))
                continue;

            if (string.IsNullOrWhiteSpace(externalFoodId))
            {
                externalFoodId = import.Food?.ExternalId?.Trim() ?? string.Empty;
            }

            FoodEntity? foodEntity = null;
            if (import.Food is { Carbs: not null } && !string.IsNullOrWhiteSpace(import.Food.ExternalId))
            {
                var foodExternalId = import.Food.ExternalId.Trim();
                var foodCacheKey = $"{connectorSource}:{foodExternalId}";

                if (batchFoodCache.TryGetValue(foodCacheKey, out var cachedFood))
                {
                    foodEntity = cachedFood;
                    UpdateFoodEntity(foodEntity, import.Food);
                }
                else
                {
                    var existing = stored.Foods.GetValueOrDefault((connectorSource, foodExternalId));

                    // A deleted food keeps its external key. The user's delete stands, as it
                    // does for every other re-imported record; a system sweep's is undone on the
                    // same row.
                    if (existing is { DeletedAt: not null } && db.BlocksRecreation(existing)
                        || (existing is not { DeletedAt: null }
                            && stored.HeldFoods.Contains(ExternalKey(connectorSource, foodExternalId))))
                    {
                        foodEntity = null;
                    }
                    else if (existing is not null)
                    {
                        foodEntity = existing;
                        UpdateFoodEntity(foodEntity, import.Food);
                        foodEntity.DeletedAt = null;
                    }
                    else
                    {
                        foodEntity = BuildFoodEntity(import.Food, connectorSource);
                        db.Foods.Add(foodEntity);
                        batchFoodCache[foodCacheKey] = foodEntity;
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(externalFoodId))
            {
                var foodCacheKey = $"{connectorSource}:{externalFoodId}";

                if (batchFoodCache.TryGetValue(foodCacheKey, out var cachedFood))
                {
                    foodEntity = cachedFood;
                }
                else if (stored.Foods.GetValueOrDefault((connectorSource, externalFoodId)) is { DeletedAt: null } live)
                {
                    foodEntity = live;
                }
            }

            if (entryEntity == null)
            {
                entryEntity = new ConnectorFoodEntryEntity
                {
                    Id = Guid.CreateVersion7(),
                    ConnectorSource = connectorSource,
                    ExternalEntryId = externalEntryId,
                    ExternalFoodId = externalFoodId,
                    FoodId = foodEntity?.Id,
                    FoodName = SentFoodName(import),
                    ConsumedAt = import.ConsumedAt,
                    LoggedAt = import.LoggedAt,
                    MealName = import.MealName ?? string.Empty,
                    Carbs = import.Carbs,
                    Protein = import.Protein,
                    Fat = import.Fat,
                    Energy = import.Energy,
                    Fiber = import.Fiber,
                    Nutrients = SerializeNutrients(import.Nutrients),
                    Servings = import.Servings,
                    ServingDescription = import.ServingDescription,
                    Status = ConnectorFoodEntryStatus.Pending,
                };

                db.ConnectorFoodEntries.Add(entryEntity);
                if (!import.IsHistory && !import.BringsItsCarbs)
                    idsForMatching.Add(entryEntity.Id);
            }
            else
            {
                entryEntity.ExternalEntryId = externalEntryId;
                entryEntity.ExternalFoodId = externalFoodId;
                entryEntity.FoodId = foodEntity?.Id ?? entryEntity.FoodId;
                entryEntity.FoodName = SentFoodName(import) ?? entryEntity.FoodName;

                // The connector reporting the entry is evidence it exists. Nothing else returns a
                // record to Pending, so a withdrawal that proves wrong is otherwise permanent.
                if (entryEntity is { Status: ConnectorFoodEntryStatus.Deleted, MatchedCarbIntakeId: not null })
                {
                    if (import.IsHistory || import.BringsItsCarbs)
                        unannounced.Add(entryEntity.Id);
                    purgedMatches.Add((entryEntity, entryEntity.Carbs));
                }
                else if (entryEntity.Status == ConnectorFoodEntryStatus.Deleted)
                {
                    entryEntity.Status = ConnectorFoodEntryStatus.Pending;
                    entryEntity.MatchedCarbIntakeId = null;
                    entryEntity.ResolvedAt = null;
                    if (!import.BringsItsCarbs)
                        idsForMatching.Add(entryEntity.Id);

                    _logger.LogInformation(
                        "Restored withdrawn food entry {FoodEntryId} after {ConnectorSource} reported it again",
                        entryEntity.Id,
                        connectorSource);
                }

                // An inferred time is re-derived every sync and can come back worse: MyFitnessPal
                // recovers the meal name per cycle, so a cycle that fails to would rewrite an 08:00
                // breakfast to an unnamed midday and move its carbs onto a different bolus. Only
                // that case is refused; a reported time, or an inferred one that names its meal,
                // still writes.
                var wouldReplaceNamedMealWithGuess =
                    import.IsTimeInferred
                    && string.IsNullOrWhiteSpace(import.MealName)
                    && !string.IsNullOrWhiteSpace(entryEntity.MealName)
                    && import.StoredMealName != entryEntity.MealName;

                if (!wouldReplaceNamedMealWithGuess)
                {
                    // Matching keys off the consumed time, and a corrected one arrives as an update
                    // rather than a create, so this is the only place the change is observable.
                    if (entryEntity.ConsumedAt != import.ConsumedAt
                        && entryEntity.Status == ConnectorFoodEntryStatus.Pending)
                    {
                        (import.IsRecorrection || import.BringsItsCarbs ? recorrected : idsForMatching).Add(entryEntity.Id);
                    }

                    entryEntity.ConsumedAt = import.ConsumedAt;
                    entryEntity.LoggedAt = import.LoggedAt;
                    entryEntity.MealName = import.MealName ?? entryEntity.MealName;
                }

                var carbs = Reported(entryEntity.Carbs, import.Carbs);
                if (entryEntity.Carbs.HasValue != carbs.HasValue
                    && entryEntity.Status == ConnectorFoodEntryStatus.Pending)
                {
                    (import.IsRecorrection || import.BringsItsCarbs ? recorrected : idsForMatching).Add(entryEntity.Id);
                }

                if (entryEntity.Carbs is null && carbs is not null
                    && entryEntity.Status == ConnectorFoodEntryStatus.Matched)
                {
                    measured[entryEntity.Id] = entryEntity;
                }

                entryEntity.Carbs = carbs;
                entryEntity.Protein = Reported(entryEntity.Protein, import.Protein);
                entryEntity.Fat = Reported(entryEntity.Fat, import.Fat);
                entryEntity.Energy = Reported(entryEntity.Energy, import.Energy);
                entryEntity.Fiber = import.Fiber;
                entryEntity.Nutrients = SerializeNutrients(import.Nutrients);
                entryEntity.Servings = import.Servings;
                entryEntity.ServingDescription = import.ServingDescription;
            }

            if (foodEntity is not null && import.Food is { IsLoggedSize: true } loggedFood && !HasSizeOf(foodEntity, loggedFood))
                otherSizes.Add((entryEntity, foodEntity, import));

            results.Add((entryEntity, foodEntity));
        }

        if (results.Count == 0)
        {
            return new ConnectorFoodEntryUpsert([], idsForMatching, recorrected);
        }

        // Only now: a later import of the batch can correct what a portion of the stored size holds.
        foreach (var (entry, food, import) in otherSizes)
            entry.Servings = PortionsOfStoredSize(food, import);

        idsForMatching.UnionWith((await MatchAgainAsync(db, purgedMatches, ct)).Where(id => !unannounced.Contains(id)));

        var foods = db.ChangeTracker.Entries<FoodEntity>().ToList();
        foreach (var food in foods)
            db.CutToStored(food);
        var foodsChanged = foods.Any(e => e.State == EntityState.Modified);

        var linesChanged = await GiveLinesTheirCarbsAsync(db, measured, ct);

        await db.SaveChangesAsync(ct);

        if (foodsChanged)
            await _changes.PublishWrittenAsync([typeof(Food)]);
        if (linesChanged)
            await _changes.PublishWrittenAsync([typeof(TreatmentFood)]);

        return new ConnectorFoodEntryUpsert(
            [.. results.Select(r => MapToDomain(r.Entry, r.Food))], idsForMatching, recorrected);
    }

    private static string? FormerIdOf(ConnectorFoodEntryImport import) =>
        string.IsNullOrWhiteSpace(import.FormerExternalEntryId) ? null : import.FormerExternalEntryId.Trim();

    private static bool IsKeptOutByFormerId(ConnectorFoodEntryImport import, StoredBatch stored) =>
        FormerIdOf(import) is { } id
        && stored.HeldFormerIds.TryGetValue(ExternalKey(import.ConnectorSource.Trim(), id), out var purgedAt)
        && import.ConsumedAt.UtcDateTime < purgedAt;

    /// <summary>
    /// The row each import takes over from its former id, as <see cref="IConnectorFoodEntryRepository.UpsertAsync"/>
    /// describes.
    /// </summary>
    private static async Task<Dictionary<ConnectorFoodEntryImport, ConnectorFoodEntryEntity>> FormerRowsAsync(
        NocturneDbContext db, IReadOnlyList<ConnectorFoodEntryImport> imports, StoredBatch stored, CancellationToken ct)
    {
        var claims = imports
            .Where(import => FormerIdOf(import) is not null
                && !string.IsNullOrWhiteSpace(import.ConnectorSource) && !string.IsNullOrWhiteSpace(import.ExternalEntryId))
            .Select(import => (Import: import, Source: import.ConnectorSource.Trim(), Id: import.ExternalEntryId.Trim()))
            .DistinctBy(claim => (claim.Source, claim.Id))
            .Where(claim => !stored.Entries.ContainsKey((claim.Source, claim.Id))
                && !stored.HeldEntries.Contains(ExternalKey(claim.Source, claim.Id))
                && !IsKeptOutByFormerId(claim.Import, stored))
            .GroupBy(claim => (claim.Source, Id: FormerIdOf(claim.Import)!))
            .Where(former => stored.Entries.ContainsKey(former.Key))
            .ToDictionary(former => stored.Entries[former.Key], former => former.Select(claim => claim.Import).ToList());

        var intakeIds = claims.Keys.Where(row => row.Status == ConnectorFoodEntryStatus.Matched)
            .Select(row => row.MatchedCarbIntakeId).OfType<Guid>().ToList();
        var intakes = intakeIds.Count == 0
            ? []
            : await db.ReadPlannedForAsync(intakeIds.Count, token => db.CarbIntakes.IncludingDeleted().AsNoTracking()
                .Where(intake => intakeIds.Contains(intake.Id))
                .Select(intake => new { intake.Id, intake.DataSource, intake.LegacyId, intake.Timestamp })
                .ToDictionaryAsync(intake => intake.Id, token), ct);

        var rows = new Dictionary<ConnectorFoodEntryImport, ConnectorFoodEntryEntity>(ReferenceEqualityComparer.Instance);
        foreach (var (row, candidates) in claims)
        {
            var intake = row is { Status: ConnectorFoodEntryStatus.Matched, MatchedCarbIntakeId: { } intakeId }
                ? intakes.GetValueOrDefault(intakeId)
                : null;
            var at = intake is not null && intake.DataSource == row.ConnectorSource
                ? new DateTimeOffset(DateTime.SpecifyKind(intake.Timestamp, DateTimeKind.Utc))
                : row.ConsumedAt;
            var fitting = candidates
                .Where(import => intake?.LegacyId is { } id && id == import.CarbIntakeLegacyId).ToList();
            if (fitting.Count == 0)
                fitting = [.. candidates.Where(import => import.ConsumedAt.ToUnixTimeMilliseconds() == at.ToUnixTimeMilliseconds())];
            if ((fitting.Find(import => import.Carbs == row.Carbs) ?? fitting.FirstOrDefault()) is { } import)
                rows[import] = row;
        }

        return rows;
    }

    /// <summary>
    /// Matches each entry whose purge kept its food line (<see cref="PurgeSourceAsync"/>) to the carb intake of that
    /// line again, when the entry has the carbs it had and the line is still what an accept of the entry writes. An
    /// entry that changed at the source, or whose line is changed or gone, waits for a match as a new one.
    /// </summary>
    /// <returns>The ids of the entries that wait.</returns>
    private async Task<List<Guid>> MatchAgainAsync(
        NocturneDbContext db, IReadOnlyCollection<(ConnectorFoodEntryEntity Entry, decimal? Carbs)> entries, CancellationToken ct)
    {
        if (entries.Count == 0)
            return [];

        var intakeIds = entries.Select(e => e.Entry.MatchedCarbIntakeId!.Value).Distinct().ToList();
        var lines = (await db.ReadPlannedForAsync(intakeIds.Count, token => db.TreatmentFoods
                .AsNoTracking()
                .Where(line => intakeIds.Contains(line.CarbIntakeId) && db.CarbIntakes.Any(intake => intake.Id == line.CarbIntakeId))
                .ToListAsync(token), ct))
            .GroupBy(line => line.CarbIntakeId)
            .ToDictionary(meal => meal.Key, meal => meal.ToList());

        var waiting = new List<Guid>();
        foreach (var (entry, carbs) in entries)
        {
            var meal = lines.GetValueOrDefault(entry.MatchedCarbIntakeId!.Value);
            if (entry.Carbs == carbs && meal is not null
                && (meal.Find(line => line.Carbs == entry.Carbs && IsLineOf(line, entry))
                    ?? meal.Find(line => IsLineOf(line, entry))) is { } own)
            {
                meal.Remove(own);
                entry.Status = ConnectorFoodEntryStatus.Matched;
                entry.ResolvedAt = _time.GetUtcNow();
                continue;
            }

            entry.Status = ConnectorFoodEntryStatus.Pending;
            entry.MatchedCarbIntakeId = null;
            entry.ResolvedAt = null;
            waiting.Add(entry.Id);
        }

        return waiting;
    }

    /// <summary>
    /// Whether <paramref name="line"/> holds the food and the carbs of <paramref name="entry"/>, or the part of them a
    /// person accepted, which the portions tell. An entry with unknown carbs has nothing to compare, so its line is
    /// the one with its id, also when a person gave that line carbs.
    /// </summary>
    private static bool IsLineOf(TreatmentFoodEntity line, ConnectorFoodEntryEntity entry) =>
        line.FoodId == entry.FoodId
        && (entry.Carbs is null
            ? line.Id == entry.Id
            : !line.CarbsUnknown
                && (line.Carbs == entry.Carbs
                    || line.Portions > 0 && line.Portions == FoodPortions.Scale(entry.Servings, entry.Carbs, line.Carbs)));

    /// <summary>
    /// Sets on the food line of each entry the carbs its source now reports, and the portions that hold them; whether
    /// there was any line.
    /// </summary>
    private static async Task<bool> GiveLinesTheirCarbsAsync(
        NocturneDbContext db, IReadOnlyDictionary<Guid, ConnectorFoodEntryEntity> measured, CancellationToken ct)
    {
        if (measured.Count == 0)
            return false;

        var ids = measured.Keys.ToList();
        var lines = await db.ReadPlannedForAsync(ids.Count, token => db.TreatmentFoods
            .Where(line => ids.Contains(line.Id) && line.CarbsUnknown)
            .ToListAsync(token), ct);
        foreach (var line in lines)
        {
            var entry = measured[line.Id];
            line.Carbs = entry.Carbs ?? 0;
            line.CarbsUnknown = false;
            line.Portions = entry.Servings;
            line.FoodId ??= entry.FoodId;
        }

        return lines.Count > 0;
    }

    /// <summary>How many imports of one source <see cref="ReadStoredAsync"/> looks up with one set of queries.</summary>
    internal const int LookupChunk = 1000;

    /// <summary>What the database holds for the keys of a batch, each row tracked.</summary>
    /// <param name="Entries">The entries, by connector source and external entry id.</param>
    /// <param name="Foods">The foods, a deleted one included, by connector source and external id.</param>
    /// <param name="HeldEntries">
    /// The entry keys (<see cref="ExternalKey"/>) a purge that keeps a source's entries out left a block for, which a
    /// resync must not undo.
    /// </param>
    /// <param name="HeldFoods">The food keys (<see cref="ExternalKey"/>) a block holds.</param>
    /// <param name="HeldFormerIds">As <paramref name="HeldEntries"/> for the former ids, each with the time of its purge.</param>
    private sealed record StoredBatch(
        Dictionary<(string Source, string Id), ConnectorFoodEntryEntity> Entries,
        Dictionary<(string Source, string Id), FoodEntity> Foods,
        HashSet<string> HeldEntries,
        HashSet<string> HeldFoods,
        Dictionary<string, DateTime> HeldFormerIds);

    private static Task<StoredBatch> ReadStoredAsync(
        NocturneDbContext db, IReadOnlyList<ConnectorFoodEntryImport> imports, CancellationToken ct)
    {
        var chunks = imports
            .Where(i => !string.IsNullOrWhiteSpace(i.ConnectorSource) && !string.IsNullOrWhiteSpace(i.ExternalEntryId))
            .GroupBy(i => i.ConnectorSource.Trim(), StringComparer.Ordinal)
            .SelectMany(bySource => bySource.Chunk(LookupChunk).Select(chunk => (
                Source: bySource.Key,
                EntryIds: chunk.SelectMany(i => i.UnmeasuredEntryIds.Append(i.ExternalEntryId.Trim())).Distinct(StringComparer.Ordinal).ToList(),
                FormerIds: chunk.Select(FormerIdOf).OfType<string>().Distinct(StringComparer.Ordinal).ToList(),
                FoodIds: chunk.Select(FoodIdOf).OfType<string>().Distinct(StringComparer.Ordinal).ToList())))
            .ToList();
        var longestList = chunks.Select(c => Math.Max(c.EntryIds.Count + c.FormerIds.Count, c.FoodIds.Count)).DefaultIfEmpty().Max();

        return db.ReadPlannedForAsync(longestList, async token =>
        {
            var stored = new StoredBatch([], [], new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal));
            foreach (var (source, entryIds, formerIds, foodIds) in chunks)
            {
                stored.HeldEntries.UnionWith(await db.HeldKeysFromAsync<ConnectorFoodEntryEntity>(
                    RecreationBlockKind.ExternalKey, entryIds.Select(id => ExternalKey(source, id)), source, token));

                foreach (var (key, purgedAt) in await db.HeldKeysSinceFromAsync<ConnectorFoodEntryEntity>(
                             RecreationBlockKind.ExternalKey, formerIds.Select(id => ExternalKey(source, id)), source, token))
                    stored.HeldFormerIds[key] = purgedAt;

                List<string> storedIds = [.. entryIds, .. formerIds];
                foreach (var entry in await db.ConnectorFoodEntries
                             .Where(e => e.ConnectorSource == source && storedIds.Contains(e.ExternalEntryId))
                             .ToListAsync(token))
                    stored.Entries[(source, entry.ExternalEntryId)] = entry;

                if (foodIds.Count == 0)
                    continue;

                stored.HeldFoods.UnionWith(await db.HeldKeysAsync<FoodEntity>(
                    RecreationBlockKind.ExternalKey, foodIds.Select(id => ExternalKey(source, id)), token));

                foreach (var food in await db.Foods.IncludingDeleted()
                             .Where(f => f.ExternalSource == source && f.ExternalId != null && foodIds.Contains(f.ExternalId))
                             .ToListAsync(token))
                    stored.Foods[(source, food.ExternalId!)] = food;
            }

            return stored;
        }, ct);
    }

    /// <summary>The external id of the food an import carries or names, or null when it does neither.</summary>
    private static string? FoodIdOf(ConnectorFoodEntryImport import) =>
        !string.IsNullOrWhiteSpace(import.Food?.ExternalId) ? import.Food.ExternalId.Trim()
        : !string.IsNullOrWhiteSpace(import.ExternalFoodId) ? import.ExternalFoodId.Trim()
        : null;

    private sealed record MissingEntry(Guid Id, string ExternalEntryId);

    /// <remarks>
    /// Only entries still awaiting a decision are missing. A matched or dismissed one has been acted on, and
    /// pending is the only status that produces match suggestions.
    /// </remarks>
    private static async Task<List<MissingEntry>> ReadMissingAsync(
        NocturneDbContext db,
        string connectorSource,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlySet<string> presentExternalEntryIds,
        CancellationToken ct)
    {
        var candidates = await db.ConnectorFoodEntries
            .AsNoTracking()
            .Where(e => e.ConnectorSource == connectorSource
                        && e.Status == ConnectorFoodEntryStatus.Pending
                        && e.ConsumedAt >= from
                        && e.ConsumedAt <= to)
            .Select(e => new MissingEntry(e.Id, e.ExternalEntryId))
            .ToListAsync(ct);

        return [.. candidates.Where(e => !presentExternalEntryIds.Contains(e.ExternalEntryId))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> FindMissingAsync(
        string connectorSource,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlySet<string> presentExternalEntryIds,
        CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var missing = await ReadMissingAsync(db, connectorSource, from, to, presentExternalEntryIds, ct);
        return [.. missing.Select(e => e.ExternalEntryId)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> MarkMissingAsDeletedAsync(
        string connectorSource,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlySet<string> presentExternalEntryIds,
        DateTimeOffset resolvedAt,
        CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);

        var removed = await ReadMissingAsync(db, connectorSource, from, to, presentExternalEntryIds, ct);
        return await WithdrawAsync(
            db, [.. removed.Select(e => e.Id)],
            db.ConnectorFoodEntries.Where(e => e.Status == ConnectorFoodEntryStatus.Pending), resolvedAt, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> MarkDeletedAsync(
        string connectorSource, IReadOnlyCollection<string> externalEntryIds, DateTimeOffset resolvedAt,
        CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var waiting = db.ConnectorFoodEntries.Where(e => e.Status == ConnectorFoodEntryStatus.Pending
            || (e.Status == ConnectorFoodEntryStatus.Matched
                && !db.CarbIntakes.Any(intake => intake.Id == e.MatchedCarbIntakeId)));
        var ids = new List<Guid>();
        foreach (var externalIds in externalEntryIds.Distinct(StringComparer.Ordinal).Chunk(LookupChunk))
            ids.AddRange(await db.ReadPlannedForAsync(externalIds.Length, token => waiting
                .AsNoTracking()
                .Where(e => e.ConnectorSource == connectorSource && externalIds.Contains(e.ExternalEntryId))
                .Select(e => e.Id)
                .ToListAsync(token), ct));
        return await WithdrawAsync(db, ids, waiting, resolvedAt, ct);
    }

    /// <summary>
    /// Withdraws each of <paramref name="ids"/> by its own claim on <paramref name="waiting"/>, as an accept claims a
    /// pending one, so one an accept linked after it was read stays linked and is not reported as withdrawn.
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> WithdrawAsync(
        NocturneDbContext db, IReadOnlyList<Guid> ids, IQueryable<ConnectorFoodEntryEntity> waiting,
        DateTimeOffset resolvedAt, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        return await db.ExecuteInTransactionJudgedByCommitAsync<IReadOnlyList<Guid>>(
            async token =>
            {
                var withdrawn = new List<Guid>(ids.Count);
                foreach (var id in ids)
                {
                    var claimed = await waiting
                        .Where(e => e.Id == id)
                        .ExecuteUpdateAsync(
                            s => s
                                .SetProperty(e => e.Status, ConnectorFoodEntryStatus.Deleted)
                                .SetProperty(e => e.MatchedCarbIntakeId, (Guid?)null)
                                .SetProperty(e => e.ResolvedAt, resolvedAt)
                                .SetProperty(e => e.SysUpdatedAt, resolvedAt.UtcDateTime),
                            token);

                    if (claimed == 1)
                    {
                        withdrawn.Add(id);
                    }
                }

                return withdrawn;
            },
            standsWithoutCheck: withdrawn => withdrawn.Count == 0,
            ct: ct);
    }

    /// <summary>
    /// The amount to store for a nutrient. A stored 0 stays when the source sends none: an entry stored before
    /// unknown amounts could be held has a 0 that can stand for either.
    /// </summary>
    private static decimal? Reported(decimal? stored, decimal? sent) => sent ?? (stored == 0 ? stored : null);

    /// <summary>The entry stored under one of <see cref="ConnectorFoodEntryImport.UnmeasuredEntryIds"/>, now under <paramref name="externalEntryId"/>.</summary>
    private static ConnectorFoodEntryEntity? TakeUnmeasured(
        StoredBatch stored, ConnectorFoodEntryImport import, string connectorSource, string externalEntryId)
    {
        foreach (var id in import.UnmeasuredEntryIds)
        {
            if (!stored.Entries.Remove((connectorSource, id), out var entry))
                continue;
            entry.ExternalEntryId = externalEntryId;
            return entry;
        }

        return null;
    }

    private static string? SentFoodName(ConnectorFoodEntryImport import) =>
        string.IsNullOrWhiteSpace(import.Food?.Name) ? null : import.Food.Name.Trim();

    private static FoodEntity BuildFoodEntity(ConnectorFoodImport food, string connectorSource)
    {
        return new FoodEntity
        {
            Id = Guid.CreateVersion7(),
            Type = "food",
            Name = food.Name,
            Category = food.BrandName ?? string.Empty,
            Subcategory = string.Empty,
            Portion = (double)food.Portion,
            Unit = UnitOf(food),
            Carbs = (double)(food.Carbs ?? 0),
            Protein = (double)(food.Protein ?? 0),
            Fat = (double)(food.Fat ?? 0),
            Energy = (double)(food.Energy ?? 0),
            ExternalSource = connectorSource,
            ExternalId = food.ExternalId,
            Gi = GlycemicIndex.Medium,
        };
    }

    private static void UpdateFoodEntity(FoodEntity entity, ConnectorFoodImport food)
    {
        entity.Name = food.Name;
        entity.Category = food.BrandName ?? string.Empty;

        // A stored portion of 0 or less is no size to keep.
        if (food.IsLoggedSize && entity.Portion > 0 && !HasSizeOf(entity, food))
            return;

        entity.Portion = (double)food.Portion;
        entity.Unit = string.IsNullOrWhiteSpace(food.Unit) ? entity.Unit : food.Unit;
        entity.Carbs = (double?)food.Carbs ?? entity.Carbs;
        entity.Protein = (double?)food.Protein ?? entity.Protein;
        entity.Fat = (double?)food.Fat ?? entity.Fat;
        entity.Energy = (double?)food.Energy ?? entity.Energy;
    }

    private static string UnitOf(ConnectorFoodImport food) => string.IsNullOrWhiteSpace(food.Unit) ? "g" : food.Unit;

    private static bool HasSizeOf(FoodEntity stored, ConnectorFoodImport food) =>
        stored.Portion == (double)food.Portion
        && HasUnitOf(stored, food);

    private static bool HasUnitOf(FoodEntity stored, ConnectorFoodImport food) =>
        string.Equals(
            stored.Unit, ColumnText.Fit(UnitOf(food), ColumnLengths.Food.Unit), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// How many portions of <paramref name="stored"/> hold what <paramref name="import"/> has eaten of the same food
    /// in another size (<see cref="ConnectorFoodImport.IsLoggedSize"/>). The carbs decide, since they also compare
    /// a cup with grams; a food with none is compared by its energy, fat or protein, and last by its size.
    /// </summary>
    private static decimal PortionsOfStoredSize(FoodEntity stored, ConnectorFoodEntryImport import)
    {
        var logged = import.Food!;
        foreach (var (held, wanted) in new[]
                 {
                     (stored.Carbs, logged.Carbs),
                     (stored.Energy, logged.Energy),
                     (stored.Fat, logged.Fat),
                     (stored.Protein, logged.Protein),
                 })
        {
            if (held > 0 && wanted > 0)
                return FoodPortions.Scale(import.Servings, held.ToDecimal(), wanted);
        }

        return HasUnitOf(stored, logged)
            ? FoodPortions.Scale(import.Servings, stored.Portion.ToDecimal(), logged.Portion)
            : import.Servings;
    }

    private static ConnectorFoodEntry MapToDomain(ConnectorFoodEntryEntity entity) =>
        MapToDomain(entity, entity.Food);

    private static ConnectorFoodEntry MapToDomain(ConnectorFoodEntryEntity entity, FoodEntity? food)
    {
        return new ConnectorFoodEntry
        {
            Id = entity.Id,
            ConnectorSource = entity.ConnectorSource,
            ExternalEntryId = entity.ExternalEntryId,
            ExternalFoodId = entity.ExternalFoodId,
            FoodId = entity.FoodId,
            Food = food != null ? FoodMapper.ToDomainModel(food) : null,
            FoodName = string.IsNullOrWhiteSpace(food?.Name) ? entity.FoodName : food.Name,
            ConsumedAt = entity.ConsumedAt,
            LoggedAt = entity.LoggedAt,
            MealName = entity.MealName,
            Carbs = entity.Carbs,
            Protein = entity.Protein,
            Fat = entity.Fat,
            Energy = entity.Energy,
            Fiber = entity.Fiber,
            Nutrients = DeserializeNutrients(entity.Nutrients),
            Servings = entity.Servings,
            ServingDescription = entity.ServingDescription,
            Status = entity.Status,
            MatchedCarbIntakeId = entity.MatchedCarbIntakeId,
            ResolvedAt = entity.ResolvedAt,
        };
    }

    private static string? SerializeNutrients(List<FoodNutrient>? nutrients) =>
        nutrients is { Count: > 0 } ? JsonSerializer.Serialize(nutrients) : null;

    private static List<FoodNutrient>? DeserializeNutrients(string? json) =>
        string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<List<FoodNutrient>>(json);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConnectorFoodEntry>> GetBySourceConsumedInAsync(
        string connectorSource, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entities = await db.ConnectorFoodEntries
            .AsNoTracking()
            .Include(e => e.Food)
            .Where(e => e.ConnectorSource == connectorSource
                        && e.Status != ConnectorFoodEntryStatus.Deleted
                        && e.ConsumedAt >= from
                        && e.ConsumedAt < to)
            .ToListAsync(ct);
        return entities.Select(MapToDomain).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConnectorFoodEntry>> GetBySourceExternalIdsAsync(
        string connectorSource, IReadOnlyCollection<string> externalEntryIds, CancellationToken ct = default)
    {
        if (externalEntryIds.Count == 0) return [];
        await using var db = await _contexts.CreateAsync(ct);
        var entities = await db.ReadPlannedForAsync(externalEntryIds.Count, token => db.ConnectorFoodEntries
            .AsNoTracking()
            .Include(e => e.Food)
            .Where(e => e.ConnectorSource == connectorSource && externalEntryIds.Contains(e.ExternalEntryId))
            .ToListAsync(token), ct);
        return entities.Select(MapToDomain).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, StoredFoodEntry>> GetStoredEntriesAsync(
        string connectorSource, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.ConnectorFoodEntries
            .AsNoTracking()
            .Where(e => e.ConnectorSource == connectorSource && e.Status != ConnectorFoodEntryStatus.Deleted)
            .Select(e => new { e.ExternalEntryId, e.MealName, e.ConsumedAt })
            .ToDictionaryAsync(e => e.ExternalEntryId, e => new StoredFoodEntry(e.MealName, e.ConsumedAt), ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string?>> GetLinkedCarbIntakesAsync(
        string connectorSource, IReadOnlyCollection<string> externalEntryIds, CancellationToken ct = default)
    {
        if (externalEntryIds.Count == 0) return new Dictionary<string, string?>();
        await using var db = await _contexts.CreateAsync(ct);
        return await db.ReadPlannedForAsync(externalEntryIds.Count, token => db.ConnectorFoodEntries
            .AsNoTracking()
            .Where(e => e.ConnectorSource == connectorSource
                        && externalEntryIds.Contains(e.ExternalEntryId))
            .Join(db.TreatmentFoods, e => e.Id, line => line.Id, (e, line) => new { e.ExternalEntryId, line.CarbIntakeId })
            .Join(db.CarbIntakes, x => x.CarbIntakeId, c => c.Id, (x, c) => new { x.ExternalEntryId, c.LegacyId })
            .ToDictionaryAsync(x => x.ExternalEntryId, x => x.LegacyId, token), ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string?>> GetTakenIdsAsync(
        string connectorSource, IReadOnlyCollection<string> externalEntryIds, CancellationToken ct = default)
    {
        var taken = new Dictionary<string, string?>(StringComparer.Ordinal);
        await using var db = await _contexts.CreateAsync(ct);
        foreach (var ids in externalEntryIds.Distinct(StringComparer.Ordinal).Chunk(LookupChunk))
        {
            var keyOf = ids.ToDictionary(id => ExternalKey(connectorSource, id), StringComparer.Ordinal);
            foreach (var key in await db.HeldKeysFromAsync<ConnectorFoodEntryEntity>(
                         RecreationBlockKind.ExternalKey, keyOf.Keys, connectorSource, ct))
                taken[keyOf[key]] = null;

            var rows = await db.ReadPlannedForAsync(ids.Length, token => db.ConnectorFoodEntries
                .AsNoTracking()
                .Where(e => e.ConnectorSource == connectorSource && ids.Contains(e.ExternalEntryId)
                            && !(e.Status == ConnectorFoodEntryStatus.Deleted && e.MealName == ""))
                .Select(e => new { e.ExternalEntryId, e.MealName })
                .ToListAsync(token), ct);
            foreach (var row in rows)
                taken[row.ExternalEntryId] = row.MealName;
        }

        return taken;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConnectorFoodEntry>> GetMatchedToAsync(
        IReadOnlyCollection<Guid> carbIntakeIds, CancellationToken ct = default)
    {
        if (carbIntakeIds.Count == 0) return [];
        await using var db = await _contexts.CreateAsync(ct);
        var entities = await db.ConnectorFoodEntries
            .AsNoTracking()
            .Include(e => e.Food)
            .Where(e => e.Status == ConnectorFoodEntryStatus.Matched
                        && e.MatchedCarbIntakeId != null
                        && carbIntakeIds.Contains(e.MatchedCarbIntakeId.Value))
            .ToListAsync(ct);
        return entities.OrderBy(e => e.ConsumedAt).Select(MapToDomain).ToList();
    }

    /// <inheritdoc />
    public async Task SetResolutionAsync(
        IReadOnlyCollection<Guid> ids,
        ConnectorFoodEntryStatus status,
        Guid? matchedCarbIntakeId,
        CancellationToken ct = default)
    {
        if (ids.Count == 0) return;
        await using var db = await _contexts.CreateAsync(ct);
        var now = _time.GetUtcNow();
        var entities = await db.ReadPlannedForAsync(
            ids.Count, token => db.ConnectorFoodEntries.Where(e => ids.Contains(e.Id)).ToListAsync(token), ct);
        foreach (var entity in entities)
        {
            entity.Status = status;
            entity.MatchedCarbIntakeId = status == ConnectorFoodEntryStatus.Matched ? matchedCarbIntakeId : null;
            entity.ResolvedAt = status == ConnectorFoodEntryStatus.Pending ? null : now;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task<ConnectorFoodEntryStats?> DescribeSourceAsync(
        string connectorSource, DateTime? since, DateTime last24Hours, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entries = db.ConnectorFoodEntries.AsNoTracking()
            .Where(e => e.ConnectorSource == connectorSource && e.Status != ConnectorFoodEntryStatus.Deleted);
        if (since is { } from)
        {
            var fromOffset = new DateTimeOffset(DateTime.SpecifyKind(from, DateTimeKind.Utc));
            entries = entries.Where(e => e.ConsumedAt >= fromOffset);
        }
        var last24 = new DateTimeOffset(DateTime.SpecifyKind(last24Hours, DateTimeKind.Utc));
        var now = last24.AddHours(24);
        var stats = await entries
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.LongCount(),
                CountLast24Hours = g.Count(e => e.ConsumedAt >= last24 && e.ConsumedAt <= now),
                Latest = g.Max(e => e.ConsumedAt <= now ? (DateTimeOffset?)e.ConsumedAt : null),
                Oldest = g.Min(e => e.ConsumedAt),
            })
            .FirstOrDefaultAsync(ct);
        return stats is null
            ? null
            : new ConnectorFoodEntryStats(stats.Count, stats.CountLast24Hours, stats.Latest?.UtcDateTime, stats.Oldest.UtcDateTime);
    }

    /// <inheritdoc />
    public async Task<ConnectorFoodEntryPurge> PurgeSourceAsync(
        string connectorSource, bool keepOut, DateTime? since = null, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync(async token =>
        {
            db.ChangeTracker.Clear();
            var source = db.ConnectorFoodEntries.Where(e => e.ConnectorSource == connectorSource);
            if (since is { } from)
            {
                var consumedFrom = new DateTimeOffset(DateTime.SpecifyKind(from, DateTimeKind.Utc));
                source = source.Where(e => e.ConsumedAt >= consumedFrom);
            }

            var stored = await source.AsNoTracking()
                .Select(e => new { e.Id, e.ExternalEntryId, e.Status })
                .ToListAsync(token);
            var deletedAt = _time.GetUtcNow();
            if (keepOut)
            {
                var keys = stored.Select(e => ExternalKey(connectorSource, e.ExternalEntryId)).ToList();
                var held = await db.ReadPlannedForAsync(keys.Count, t => db.HeldKeysFromAsync<ConnectorFoodEntryEntity>(
                    RecreationBlockKind.ExternalKey, keys, connectorSource, t), token);
                foreach (var key in keys.Where(key => !held.Contains(key)))
                    db.RecreationBlocks.Add(new RecreationBlockEntity
                    {
                        TenantId = db.TenantId,
                        RecordTable = EntryTable,
                        KeyKind = RecreationBlockKind.ExternalKey,
                        Key = key,
                        DataSource = connectorSource,
                        DeletedAt = deletedAt.UtcDateTime,
                    });
            }
            else
            {
                await db.ReleaseAsync<ConnectorFoodEntryEntity>(new RecordSelector.BySource(connectorSource), token);
            }

            // Only the rows read above, since a row a sync adds meanwhile has no block. Whether one is matched is judged
            // by the row now, so an entry that an accept links meanwhile is among the matched ones read next.
            var ids = stored.Select(e => e.Id).ToList();
            var purged = db.ConnectorFoodEntries.Where(e => ids.Contains(e.Id));
            var lines = (await db.ReadPlannedForAsync(ids.Count, t => db.EntryLinesAsync(purged, t), token))
                .Select(food => food.LineId).ToList();
            await db.ReadPlannedForAsync(
                lines.Count,
                t => db.TreatmentFoods.PurgeAsync(
                    line => lines.Contains(line.Id)
                        && db.CarbIntakes.Any(intake => intake.Id == line.CarbIntakeId && intake.DataSource == connectorSource
                            && intake.DeletedAt != null && !EF.Property<bool>(intake, NocturneDbContext.DeletedByUserProperty)), t),
                token);
            await db.ReadPlannedForAsync(
                ids.Count, t => purged.Where(e => e.MatchedCarbIntakeId == null).ExecuteDeleteAsync(t), token);

            var matched = await db.ReadPlannedForAsync(ids.Count, t => purged.ToListAsync(t), token);
            var intakeIds = matched.Select(e => e.MatchedCarbIntakeId!.Value).Distinct().ToList();
            var live = await db.ReadPlannedForAsync(intakeIds.Count, t => db.CarbIntakes
                .Where(intake => intakeIds.Contains(intake.Id))
                .Select(intake => intake.Id)
                .ToHashSetAsync(t), token);
            foreach (var entry in matched)
            {
                if (!live.Contains(entry.MatchedCarbIntakeId!.Value))
                {
                    db.ConnectorFoodEntries.Remove(entry);
                }
                else if (entry.Status != ConnectorFoodEntryStatus.Deleted)
                {
                    db.Entry(entry).CurrentValues.SetValues(new ConnectorFoodEntryEntity
                    {
                        Id = entry.Id,
                        TenantId = entry.TenantId,
                        ConnectorSource = entry.ConnectorSource,
                        ExternalEntryId = entry.ExternalEntryId,
                        ConsumedAt = entry.ConsumedAt,
                        Carbs = entry.Carbs,
                        Status = ConnectorFoodEntryStatus.Deleted,
                        MatchedCarbIntakeId = entry.MatchedCarbIntakeId,
                        ResolvedAt = deletedAt,
                        SysCreatedAt = entry.SysCreatedAt,
                        SysUpdatedAt = entry.SysUpdatedAt,
                    });
                }
            }

            await db.SaveChangesAsync(token);
            return new ConnectorFoodEntryPurge(
                stored.Count(e => e.Status != ConnectorFoodEntryStatus.Deleted),
                [.. stored.Where(e => e.Status == ConnectorFoodEntryStatus.Pending).Select(e => e.Id)]);
        }, standsWithoutCheck: _ => false, ct: ct);
    }

    private const string EntryTable = "connector_food_entries";

    private static string ExternalKey(string connectorSource, string externalEntryId) =>
        $"{connectorSource}|{externalEntryId}";
}
