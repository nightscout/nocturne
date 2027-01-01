using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Foods;
using Nocturne.API.Services.Uploads;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Domain service implementation for <see cref="Food"/> operations.
/// On a <see cref="FoodWriteMode.Native"/> create or update, sanitizes food records via
/// <see cref="IDocumentProcessingService"/> and on create deduplicates by a composite key built from all food properties.
/// </summary>
/// <seealso cref="IFoodService"/>
/// <seealso cref="IFoodRepository"/>
/// <seealso cref="IDocumentProcessingService"/>
public class FoodService : IFoodService
{
    private readonly IFoodRepository _food;
    private readonly IDocumentProcessingService _documentProcessingService;
    private readonly IDataEventSink<Food> _events;
    private readonly IAuditContext _auditContext;
    private readonly ILogger<FoodService> _logger;
    private readonly IRejectedUploadRecorder? _rejected;
    private readonly IUpstreamDeletion<Food>? _upstreamDeletion;
    private readonly ServedFoodNames? _names;

    /// <summary>
    /// Initializes a new instance of <see cref="FoodService"/>.
    /// </summary>
    /// <param name="food">The food repository for data access.</param>
    /// <param name="documentProcessingService">Service for HTML sanitization of food fields.</param>
    /// <param name="events">The event sink for broadcasting create/update/delete events.</param>
    /// <param name="auditContext">The scope's audit actor, attributed to the system for the deletes an <c>isValid: false</c> upload makes.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="rejected">Keeps the foods that were refused; none in tests that do not look.</param>
    /// <param name="upstreamDeletion">Removes the upstream copy of a food a person deletes; none without a write-back connector.</param>
    /// <param name="names">Tells of the treatments a write of a food changes; none in tests that do not look.</param>
    /// <exception cref="ArgumentNullException">Thrown when any required parameter is <see langword="null"/>.</exception>
    public FoodService(
        IFoodRepository food,
        IDocumentProcessingService documentProcessingService,
        IDataEventSink<Food> events,
        IAuditContext auditContext,
        ILogger<FoodService> logger,
        IRejectedUploadRecorder? rejected = null,
        IUpstreamDeletion<Food>? upstreamDeletion = null,
        ServedFoodNames? names = null
    )
    {
        _food =
            food ?? throw new ArgumentNullException(nameof(food));
        _documentProcessingService =
            documentProcessingService
            ?? throw new ArgumentNullException(nameof(documentProcessingService));
        _events =
            events
            ?? throw new ArgumentNullException(nameof(events));
        _auditContext = auditContext ?? throw new ArgumentNullException(nameof(auditContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _rejected = rejected;
        _upstreamDeletion = upstreamDeletion;
        _names = names;
    }

    /// <summary>Runs <paramref name="write"/>, which writes the catalog, as <see cref="ServedFoodNames.AnnouncingFoodsAsync{T}"/> does.</summary>
    private Task<T> NamingAsync<T>(Func<Task<T>> write, CancellationToken ct) => _names?.AnnouncingFoodsAsync(write, ct) ?? write();

    /// <inheritdoc />
    public async Task<IEnumerable<Food>> GetFoodAsync(
        string? find = null,
        int count = 100,
        int skip = 0,
        CancellationToken cancellationToken = default
    )
    {
        // Stryker disable once Statement,String : a debug trace line, not behaviour
        _logger.LogDebug(
            "Getting food records with find: {Find}, count: {Count}, skip: {Skip}",
            LogText.Sanitize(find),
            count,
            skip
        );
        return await _food.SearchFoodAsync(find, count, skip, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Food?> GetFoodByIdAsync(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        // Stryker disable once Statement,String : a debug trace line, not behaviour
        _logger.LogDebug("Getting food record by ID: {Id}", LogText.Sanitize(id));
        return await _food.GetFoodByIdAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<BulkWrite<Food>> CreateFoodAsync(
        IEnumerable<Food> foods,
        FoodWriteMode mode,
        CancellationToken cancellationToken = default
    )
    {
        var foodList = foods.Where(f => f != null).ToList();
        _logger.LogDebug("Creating {Count} food records", foodList.Count);

        var (processed, refused) = await RefuseUnstorableAsync(ProcessFoodDocuments(foodList).ToList());
        if (!processed.Any(f => f.IsValid == false))
        {
            var stored = processed.Count == 0 ? [] : await PersistCreatedAsync(processed, cancellationToken);
            return new BulkWrite<Food>(stored, LeftDeleted(stored)) { Rejected = refused };
        }

        var written = await CreateWithInvalidAsync(processed, announce: true, cancellationToken);
        return new BulkWrite<Food>(written, written.SkippedDeleted) { Invalidated = written.Invalidated, Rejected = refused };

        IEnumerable<Food> ProcessFoodDocuments(IEnumerable<Food> documents)
        {
            var processed = new List<Food>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var food in documents)
            {
                if (mode == FoodWriteMode.Legacy)
                {
                    _documentProcessingService.PurifyDocument(food);
                    food.AsWholeDocument();
                    processed.Add(food);
                    continue;
                }

                if (!TrySanitizeFood(food))
                {
                    _logger.LogWarning("Skipping food entry {Id} whose name is empty after sanitizing", food.Id);
                    continue;
                }

                var dedupKey = BuildDedupKey(food);
                if (!seenKeys.Add(dedupKey))
                {
                    _logger.LogDebug("Skipping duplicate food entry with key {Key}", dedupKey);
                    continue;
                }

                processed.Add(food);
            }

            return processed;
        }

        string BuildDedupKey(Food food)
        {
            var builder = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(food.Id))
            {
                builder.Append(food.Id).Append('|');
            }

            builder
                .Append(food.Type)
                .Append('|')
                .Append(food.Name)
                .Append('|')
                .Append(food.Category)
                .Append('|')
                .Append(food.Subcategory)
                .Append('|')
                .Append(food.Unit)
                .Append('|')
                .Append(food.Portion.ToString(CultureInfo.InvariantCulture))
                .Append('|')
                .Append(food.Carbs.ToString(CultureInfo.InvariantCulture))
                .Append('|')
                .Append(food.Fat.ToString(CultureInfo.InvariantCulture))
                .Append('|')
                .Append(food.Protein.ToString(CultureInfo.InvariantCulture))
                .Append('|')
                .Append(food.Energy.ToString(CultureInfo.InvariantCulture))
                .Append('|')
                .Append(food.Gi)
                .Append('|')
                .Append(food.Position)
                .Append('|')
                .Append(food.HideAfterUse)
                .Append('|')
                .Append(food.Hidden);

            if (food.Foods?.Count > 0)
            {
                foreach (
                    var quickPick in food.Foods.OrderBy(
                        f => f.Name,
                        StringComparer.OrdinalIgnoreCase
                    )
                )
                {
                    builder
                        .Append('|')
                        .Append(quickPick.Name)
                        .Append(':')
                        .Append(quickPick.Unit)
                        .Append(':')
                        .Append(quickPick.Portion.ToString(CultureInfo.InvariantCulture))
                        .Append(':')
                        .Append(quickPick.Portions.ToString(CultureInfo.InvariantCulture))
                        .Append(':')
                        .Append(quickPick.Carbs.ToString(CultureInfo.InvariantCulture));
                }
            }

            return builder.ToString();
        }
    }

    /// <inheritdoc />
    public async Task<Food> CreateNativeFoodAsync(Food food, CancellationToken cancellationToken = default)
    {
        if (!TrySanitizeFood(food))
        {
            throw new FoodNameRequiredException();
        }

        if (string.IsNullOrEmpty(food.Id))
            StateTypedZeros(food);

        var created = await PersistCreatedAsync([food], cancellationToken);
        return created.First();
    }

    /// <summary>
    /// Takes a new food as a whole document, less the zeros the food form fills in. The form has a person type the carbs
    /// and the portion, and starts every other amount at 0. It makes no quickpick, so the foods of one state no 0 either.
    /// </summary>
    private static void StateTypedZeros(Food food)
    {
        foreach (var amount in Food.Amounts.Where(a => a.Name is not ("carbs" or "portion") && a.Get(food) == 0))
            amount.Set(food, null);
        foreach (var item in food.Foods ?? [])
            foreach (var amount in QuickPickFood.Amounts.Where(a => a.Get(item) == 0))
                amount.Set(item, null);
        food.AsWholeDocument();
    }

    /// <inheritdoc />
    public async Task<int> ImportFoodAsync(IReadOnlyList<Food> foods, CancellationToken cancellationToken = default)
    {
        if (foods.Count == 0)
            return 0;

        _documentProcessingService.PurifyDocuments(foods);
        foreach (var food in foods)
            food.AsWholeDocument();

        var (storable, refused) = await RefuseUnstorableAsync(foods);
        if (storable.Count > 0)
            await CreateWithInvalidAsync(storable, announce: false, cancellationToken);
        return refused.Count;
    }

    /// <summary>Leaves out the foods <see cref="UnstorableText"/> refuses and keeps the cause in the rejected uploads.</summary>
    private async Task<(List<Food> Storable, IReadOnlyList<BulkWriteRejection<Food>> Refused)> RefuseUnstorableAsync(
        IReadOnlyList<Food> foods)
    {
        var split = UnstorableText.Split(foods, UnstorableText.ReasonFor);
        await UnstorableText.RecordAsync(split.Refused, UnstorableText.Of, _rejected);
        return split;
    }

    /// <summary>
    /// Creates <paramref name="processed"/>, settling the foods sent with <c>isValid: false</c> by
    /// <see cref="InvalidUploads{TUpload}"/>: one whose id a live food holds deletes it, and one whose id
    /// no food holds is stored already deleted. A food is named only by its id. <paramref name="announce"/> says
    /// whether the writes and deletes are broadcast and told to <see cref="IDataEventSink{T}"/>.
    /// </summary>
    /// <returns>Each food as stored, or as given where it wrote nothing.</returns>
    private async Task<BulkWrite<Food>> CreateWithInvalidAsync(
        List<Food> processed, bool announce, CancellationToken cancellationToken)
    {
        var ids = processed.Where(f => f.IsValid == false && !string.IsNullOrEmpty(f.Id)).Select(f => f.Id!).ToList();
        var stored = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (id, isDeleted) in await _food.GetStoredIdsAsync(ids, cancellationToken))
            stored[StoredKey(id)] = isDeleted;

        var indexed = processed.Select((food, index) => (Food: food, Index: index)).ToList();
        var sorted = await InvalidUploads<(Food Food, int Index)>.SortAsync(indexed, indexed, new(
            f => string.IsNullOrEmpty(f.Food.Id) ? null : f.Food.Id,
            f => f.Index,
            f => f.Food.IsValid,
            (f, valid) => f.Food.IsValid = valid,
            f => stored.TryGetValue(StoredKey(f.Food.Id!), out var deleted) && !deleted,
            _ => true,
            (unstored, _) => Task.FromResult<IReadOnlySet<string>>(
                unstored.Where(id => stored.GetValueOrDefault(StoredKey(id))).ToHashSet(StringComparer.Ordinal)),
            Key: StoredKey), cancellationToken);

        var served = new Dictionary<Food, Food>(ReferenceEqualityComparer.Instance);
        var invalidated = new HashSet<Food>(ReferenceEqualityComparer.Instance);
        using (SystemAuditScope.Push(_auditContext, keepWriter: true))
        {
            foreach (var (food, _) in sorted.Invalidating.DistinctBy(f => StoredKey(f.Food.Id!), StringComparer.Ordinal))
            {
                var deleted = announce
                    ? await DeleteAsync(food.Id!, upstream: null, cancellationToken)
                    : await NamingAsync(() => _food.DeleteFoodAsync(food.Id!, WriteOrigin.Backfill, cancellationToken), cancellationToken);
                if (deleted)
                    invalidated.Add(food);
            }

            var storedDeleted = sorted.StoredDeleted.Select(f => f.Food).ToList();
            if (storedDeleted.Count > 0)
            {
                foreach (var (food, row) in storedDeleted.Zip(await _food.StoreDeletedAsync(storedDeleted, cancellationToken)))
                    served[food] = row;
            }
        }

        var leftDeleted = 0;
        var writing = sorted.Writing.Select(f => f.Food).ToList();
        if (writing.Count > 0)
        {
            var rows = announce
                ? await PersistCreatedAsync(writing, cancellationToken)
                : (await NamingAsync(() => _food.CreateFoodAsync(writing, WriteOrigin.Backfill, cancellationToken), cancellationToken)).ToList();
            leftDeleted = LeftDeleted(rows);
            foreach (var (food, row) in writing.Zip(rows))
                served[food] = row;
        }

        return new BulkWrite<Food>([.. processed.Select(f => served.GetValueOrDefault(f, f))], leftDeleted)
        {
            Invalidated = [.. processed.Where(invalidated.Contains)],
        };
    }

    /// <summary>How many foods of <paramref name="rows"/> the create did not write because they stay deleted, one an id.</summary>
    private static int LeftDeleted(IEnumerable<Food> rows) =>
        rows.Where(f => f.IsValid == false).DistinctBy(f => f.Id, StringComparer.Ordinal).Count();

    private static string StoredKey(string id) => RecordIdKey.ParseIdToGuid(id).ToString();

    private async Task<List<Food>> PersistCreatedAsync(List<Food> processedList, CancellationToken cancellationToken)
    {
        var createdFoods = await NamingAsync(() => _food.CreateFoodAsync(processedList, WriteOrigin.Live, cancellationToken), cancellationToken);
        var resultList = createdFoods.ToList();

        var announced = resultList.Where(f => f.IsValid != false)
            .GroupBy(f => f.Id, StringComparer.Ordinal).Select(g => g.Last()).ToList();
        if (announced.Count > 0)
            await _events.OnCreatedAsync(announced, cancellationToken);

        // Stryker disable once Statement,String : a debug trace line, not behaviour
        _logger.LogDebug("Successfully created {Count} food records", resultList.Count);
        return resultList;
    }

    private bool TrySanitizeFood(Food food)
    {
        _documentProcessingService.PurifyDocument(food);
        food.Type = Trimmed(food.Type, "food");
        food.Category = Trimmed(food.Category);
        food.Subcategory = Trimmed(food.Subcategory);
        food.Name = Trimmed(food.Name);
        if (food.Name.Length == 0)
        {
            return false;
        }

        food.Unit = Trimmed(food.Unit);
        food.ApplyUnitAndGiDefaults();

        if (food.Foods == null || food.Foods.Count == 0)
        {
            return true;
        }

        foreach (var quickPick in food.Foods)
        {
            quickPick.Name = Trimmed(quickPick.Name);
            quickPick.Unit = Trimmed(quickPick.Unit);
        }

        return true;
    }

    private static string Trimmed(string? value, string defaultValue = "")
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? defaultValue : trimmed;
    }

    /// <inheritdoc />
    public async Task<Food?> UpdateFoodAsync(
        string id,
        Food food,
        FoodWriteMode mode,
        CancellationToken cancellationToken = default
    )
    {
        if (mode == FoodWriteMode.Native && !TrySanitizeFood(food))
        {
            throw new FoodNameRequiredException();
        }

        if (mode == FoodWriteMode.Legacy)
            food.AsWholeDocument();

        // Stryker disable once Statement,String : a debug trace line, not behaviour
        _logger.LogDebug("Updating food record with ID: {Id}", LogText.Sanitize(id));

        await UnstorableText.RefuseEditAsync(food, UnstorableText.ReasonFor, UnstorableText.Of, _rejected);
        var updatedFood = await NamingAsync(() => _food.UpdateFoodAsync(id, food, cancellationToken), cancellationToken);

        if (updatedFood != null)
        {
            await _events.OnUpdatedAsync(updatedFood, cancellationToken);
            // Stryker disable once Statement,String : a debug trace line, not behaviour
            _logger.LogDebug("Successfully updated food record with ID: {Id}", LogText.Sanitize(id));
        }

        return updatedFood;
    }

    /// <inheritdoc />
    public Task<bool> DeleteFoodAsync(string id, CancellationToken cancellationToken = default) =>
        DeleteAsync(id, _upstreamDeletion, cancellationToken);

    private async Task<bool> DeleteAsync(string id, IUpstreamDeletion<Food>? upstream, CancellationToken cancellationToken)
    {
        // Stryker disable once Statement,String : a debug trace line, not behaviour
        _logger.LogDebug("Deleting food record with ID: {Id}", LogText.Sanitize(id));

        var existing = await _food.GetFoodByIdAsync(id, cancellationToken);
        // The caller may name the food by its row or by the id v3 serves, and it goes upstream under neither.
        var deleted = await upstream.AroundAsync(
            existing?.Id ?? id,
            () => NamingAsync(() => _food.DeleteFoodAsync(id, WriteOrigin.Live, cancellationToken), cancellationToken),
            done => done,
            cancellationToken);

        if (deleted)
        {
            await _events.OnDeletedAsync(existing, cancellationToken);
            // Stryker disable once Statement,String : a debug trace line, not behaviour
            _logger.LogDebug("Successfully deleted food record with ID: {Id}", LogText.Sanitize(id));
        }

        return deleted;
    }

    /// <inheritdoc />
    public async Task<long> BulkDeleteFoodAsync(
        string? find,
        CancellationToken cancellationToken = default
    )
    {
        // Stryker disable once Statement,String : a debug trace line, not behaviour
        _logger.LogDebug("Bulk deleting food records matching: {Find}", LogText.Sanitize(find));

        var deletedCount = await NamingAsync(() => _food.BulkDeleteFoodAsync(find, cancellationToken), cancellationToken);

        await _events.OnBulkDeletedAsync(deletedCount, cancellationToken);

        return deletedCount;
    }
}
