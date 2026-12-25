using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Filters;
using Nocturne.API.Helpers;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Controllers.V3;

/// <summary>
/// Nightscout food: food records, with paging, field selection, sorting and filtering. A client can list, read,
/// create, update and delete food records, and read changes since a given modified time.
/// </summary>
/// <remarks>
/// Provides full V3 API compatibility with Nightscout food endpoints, at /api/v3/food.
/// </remarks>
/// <seealso cref="IFoodRepository"/>
/// <seealso cref="IFoodService"/>
/// <seealso cref="Food"/>
/// <seealso cref="BaseV3Controller{T}"/>
[ApiController]
[Tags("V3")]
[Route("api/v3/[controller]")]
[Authorize(Policy = PolicyNames.HasPermissions)]
public class FoodController : BaseV3Controller<Food>
{
    private readonly IFoodRepository _foods;
    private readonly IFoodService _foodService;

    public FoodController(
        IFoodRepository foods,
        IFoodService foodService,
        IDocumentProcessingService documentProcessingService,
        ILogger<FoodController> logger
    )
        : base(documentProcessingService, logger)
    {
        _foods = foods;
        _foodService = foodService;
    }

    /// <summary>
    /// Get food records with V3 API features including pagination, field selection, and advanced filtering
    /// </summary>
    /// <returns>V3 food collection response</returns>
    [HttpGet]
    [NightscoutEndpoint("/api/v3/food")]
    [ProducesResponseType(typeof(V3CollectionResponse<object>), 200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(304)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.FoodRead)]
    [ErrorEnvelope]
    public async Task<ActionResult> GetFood(CancellationToken cancellationToken = default)
    {
        var parameters = ParseV3QueryParameters();

        // Extract type filter from V3 filter criteria (type$eq=food or type$eq=quickpick)
        var typeFilter = parameters.FilterCriteria.FirstOrDefault(f =>
            f.Field.Equals("type", StringComparison.OrdinalIgnoreCase) && f.Operator == "eq"
        );
        var type = typeFilter?.Value?.ToString();

        // Get all food records - we'll apply V3 filtering in memory
        var foodRecords = await _foods.GetFoodWithAdvancedFilterAsync(
            count: int.MaxValue, // Get all, filter later
            skip: 0,
            findQuery: null,
            type: type,
            cancellationToken: cancellationToken
        );

        var foodList = foodRecords.ToList();

        // Apply V3 filter criteria
        foodList = ApplyV3FilterCriteria(foodList, parameters.FilterCriteria);
        foodList = OrderFood(foodList, parameters.Sort);

        // Apply pagination
        foodList = foodList.Skip(parameters.Offset).Take(parameters.Limit).ToList();

        // Check for conditional requests (304 Not Modified)
        var lastModified = GetLastModified(foodList.Cast<object>());

        if (lastModified.HasValue && ShouldReturn304(lastModified.Value, parameters))
        {
            return this.NotModified();
        }

        _logger.LogDebug(
            "Successfully returned {Count} food records with V3 format",
            foodList.Count
        );

        // CreateV3CollectionResponse returns the properly formatted IActionResult
        return (ActionResult)CreateV3CollectionResponse(
            foodList.Select(f => ToV3Document(f, f.Id)).ToList(),
            parameters,
            lastModified
        );
    }

    /// <summary>
    /// Get food records modified since a given timestamp (for AAPS incremental sync).
    /// When no newer records exist, the response still carries a cursor <c>ETag</c> equal to the requested timestamp.
    /// </summary>
    /// <param name="lastModified">Unix timestamp in milliseconds. Only foods modified after this time are returned.</param>
    /// <param name="limit">Maximum number of foods to return (1-1000, default 1000).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>V3 collection of <see cref="Food"/> records modified since the given timestamp.</returns>
    /// <remarks>
    /// AAPS requires a parseable cursor ETag on this response even when it is empty (its food
    /// loader throws on a missing ETag), so the request cursor is echoed back when no newer
    /// records exist.
    /// </remarks>
    /// <response code="200">Foods modified since the given timestamp.</response>
    /// <response code="500">Internal server error.</response>
    [HttpGet("history/{lastModified:long}")]
    [NightscoutEndpoint("/api/v3/food/history/{lastModified}")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.FoodRead)]
    [ErrorEnvelope]
    public Task<ActionResult> GetFoodHistory(
        long lastModified,
        [FromQuery] int limit = 1000,
        CancellationToken cancellationToken = default
    )
        =>
        CreateV3HistoryResponseAsync(
            "food",
            lastModified,
            limit,
            (since, take) => _foods.GetFoodModifiedSinceAsync(since, take, cancellationToken),
            records => records.Select(f => ToV3Document(f, f.Id)).ToList(),
            echoRequestCursorWhenEmpty: true
        );

    /// <summary>
    /// Apply V3 filter criteria to a list of food records
    /// </summary>
    private static readonly IReadOnlyDictionary<string, Func<Food, object?>> SortKeys =
        new Dictionary<string, Func<Food, object?>>
        {
            ["name"] = f => f.Name,
            ["category"] = f => f.Category,
            ["subcategory"] = f => f.Subcategory,
            ["type"] = f => f.Type,
            ["unit"] = f => f.Unit,
            ["portion"] = f => f.Portion,
            ["carbs"] = f => f.Carbs,
            ["fat"] = f => f.Fat,
            ["protein"] = f => f.Protein,
            ["energy"] = f => f.Energy,
            ["gi"] = f => f.Gi,
            ["position"] = f => f.Position,
            ["created_at"] = f => f.CreatedAt,
            ["date"] = f => f.Date,
            ["srvModified"] = f => f.SrvModified,
            ["srvCreated"] = f => f.SrvCreated,
        };

    /// <summary>
    /// Orders the filtered foods by the sort field when it is one of <see cref="SortKeys"/>, and by
    /// name otherwise, breaking ties by name then identifier in the same direction.
    /// </summary>
    private static List<Food> OrderFood(List<Food> foods, V3Sort sort)
    {
        var key = SortKeys.GetValueOrDefault(sort.Field ?? string.Empty, SortKeys["name"]);
        var comparer = Comparer<object?>.Create(CompareSortKeys);

        return (sort.Descending
                ? foods.OrderByDescending(key, comparer)
                    .ThenByDescending(f => f.Name, StringComparer.Ordinal)
                    .ThenByDescending(f => f.Id, StringComparer.Ordinal)
                : foods.OrderBy(key, comparer)
                    .ThenBy(f => f.Name, StringComparer.Ordinal)
                    .ThenBy(f => f.Id, StringComparer.Ordinal))
            .ToList();
    }

    private static int CompareSortKeys(object? left, object? right) =>
        (left, right) switch
        {
            (null, null) => 0,
            (null, _) => -1,
            (_, null) => 1,
            (string a, string b) => string.CompareOrdinal(a, b),
            _ => ((IComparable)left).CompareTo(right),
        };

    private List<Food> ApplyV3FilterCriteria(List<Food> foods, List<V3FilterCriteria> criteria)
    {
        if (criteria == null || criteria.Count == 0)
            return foods;

        foreach (var filter in criteria)
        {
            // Skip type filter as it's already applied at the database level
            if (filter.Field.Equals("type", StringComparison.OrdinalIgnoreCase))
                continue;

            var regex = filter is { Operator: "re", Value: string pattern } ? BoundedRegex.Create(pattern) : null;
            foods = foods.Where(f => MatchesFilter(f, filter, regex)).ToList();
            if (regex?.Abandoned == true)
                _logger.LogWarning("A food $re filter ran out of its time budget; matches may be incomplete");
        }

        return foods;
    }

    /// <summary>
    /// Check if a food record matches a filter criterion
    /// </summary>
    private bool MatchesFilter(Food food, V3FilterCriteria filter, BoundedRegex? regex)
    {
        var fieldValue = GetFieldValue(food, filter.Field);
        if (fieldValue == null && filter.Value == null)
            return true;
        if (fieldValue == null || filter.Value == null)
            return false;

        return filter.Operator switch
        {
            "eq" => CompareValues(fieldValue, filter.Value) == 0,
            "ne" => CompareValues(fieldValue, filter.Value) != 0,
            "gt" => CompareValues(fieldValue, filter.Value) > 0,
            "gte" => CompareValues(fieldValue, filter.Value) >= 0,
            "lt" => CompareValues(fieldValue, filter.Value) < 0,
            "lte" => CompareValues(fieldValue, filter.Value) <= 0,
            "in" => filter.Value is string s && s.Split(',').Contains(KeptField.LenientString(fieldValue)),
            "nin" => filter.Value is string s2 && !s2.Split(',').Contains(KeptField.LenientString(fieldValue)),
            "re" => regex?.IsMatch(KeptField.LenientString(fieldValue) ?? "") == true,
            _ => true,
        };
    }

    /// <summary>
    /// Get field value from a food object using reflection
    /// </summary>
    private object? GetFieldValue(Food food, string fieldName)
    {
        if (fieldName.Equals("_id", StringComparison.OrdinalIgnoreCase)
            || fieldName.Equals("identifier", StringComparison.OrdinalIgnoreCase))
            return MongoObjectId.Coerce(food.Id);

        // Map lowercase field names to property names
        var propertyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "Type",
            ["category"] = "Category",
            ["subcategory"] = "Subcategory",
            ["name"] = "Name",
            ["portion"] = "Portion",
            ["carbs"] = "Carbs",
            ["fat"] = "Fat",
            ["protein"] = "Protein",
            ["energy"] = "Energy",
            ["gi"] = "Gi",
            ["unit"] = "Unit",
            ["hidden"] = "Hidden",
            ["hideafteruse"] = "HideAfterUse",
            ["position"] = "Position",
            ["date"] = "Date",
            ["utcOffset"] = "UtcOffset",
            ["srvModified"] = "SrvModified",
            ["srvCreated"] = "SrvCreated",
        };

        if (!propertyMap.TryGetValue(fieldName, out var propName))
            propName = fieldName;

        var prop = typeof(Food).GetProperty(propName);
        return prop?.GetValue(food);
    }

    /// <summary>
    /// Compare two values for filtering
    /// </summary>
    private int CompareValues(object a, object b)
    {
        // Try numeric comparison
        if (SourceNumber.Of(a) is { } numA && SourceNumber.Of(b) is { } numB)
            return numA.CompareTo(numB);

        // String comparison (case-insensitive)
        return string.Compare(KeptField.LenientString(a), KeptField.LenientString(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Get a specific food record by ID with V3 format
    /// </summary>
    /// <param name="id">Food ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Single food record in V3 format</returns>
    [HttpGet("{id}")]
    [NightscoutEndpoint("/api/v3/food/{id}")]
    [ProducesResponseType(typeof(V3Envelope<object>), 200)]
    [ProducesResponseType(304)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.FoodRead)]
    [ErrorEnvelope]
    public async Task<ActionResult> GetFoodById(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "V3 food by ID endpoint requested for ID {Id} from {RemoteIpAddress}",
            id,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        var food = await _foods.GetFoodByIdAsync(id, cancellationToken);

        if (food == null)
            return await FoodMissingAsync(id, cancellationToken);

        if (DocumentNotModified(food.SrvModified) is { } notModified)
            return notModified;

        var parameters = ParseV3QueryParameters(isSearch: false); // Apply field selection if specified
        var result = ApplyFieldSelection(new[] { ToV3Document(food, food.Id) }, parameters.Fields)
            .FirstOrDefault();

        _logger.LogDebug("Successfully returned food with ID {Id}", id);

        return CreateV3SuccessResponse(result!);
    }

    /// <summary>
    /// Create new food records with V3 format
    /// Nightscout V3 API requires date field validation before processing
    /// </summary>
    /// <param name="foodData">Food data to create (single object or array)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The <see cref="V3CreateResponse"/> for one document; the created records for an array.</returns>
    [HttpPost]
    [V3UploadDate]
    [Authorize]
    [RequireScope(Scope.FoodReadWrite)]
    [NightscoutEndpoint("/api/v3/food")]
    [ProducesResponseType(typeof(V3CreateResponse), 200)]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> CreateFood(
        [FromBody] JsonElement foodData,
        CancellationToken cancellationToken = default
    )
    {
        // Check for empty request body first (Nightscout returns "Bad or missing request body")
        if (IsEmptyRequestBody(foodData))
        {
            return CreateV3ErrorResponse(400, "Bad or missing request body");
        }

        // Nightscout V3 API validates common fields (including date) before processing
        // For arrays, validate each element; for single objects, validate directly
        if (foodData.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in foodData.EnumerateArray())
            {
                var validationError = ValidateV3CommonFields(element);
                if (validationError != null)
                {
                    return validationError;
                }
            }
        }
        else if (foodData.ValueKind == JsonValueKind.Object)
        {
            var validationError = ValidateV3CommonFields(foodData);
            if (validationError != null)
            {
                return validationError;
            }
        }

        var foodRecords = ParseCreateRequestFromJsonElement(foodData);

        if (!foodRecords.Any())
        {
            return CreateV3ErrorResponse(
                400,
                "Invalid request body",
                "Request body must contain valid food data"
            );
        }

        var single = foodData.ValueKind == JsonValueKind.Object ? foodRecords.Single() : null;
        if (single is { Id: null or "" })
        {
            single.Id = DerivedId(foodData, single);
            // The uploader did not choose this id, so an erased food does not keep the same one from being added again
            if (await IsErasedAsync(V3Collection.Food, single.Id, cancellationToken))
                single.Id = null;
        }
        else if (await IsErasedAsync(V3Collection.Food, single?.Id, cancellationToken))
        {
            return V3Deduplicated(single!.Id, srvModified: null);
        }

        // Process each food record (date parsing, validation, etc.)
        foreach (var food in foodRecords)
        {
            if (ProcessFoodForCreation(food) is { } refused)
            {
                return refused;
            }
        }

        if (single is { IsValid: not false }
            && await _foods.GetFoodByIdAsync(single.Id!, cancellationToken) is { } stored)
        {
            if (UnwrittenUpdateAnswer(
                    V3Collection.Food, foodData, ToV3Document(stored, stored.Id), single.Id!,
                    replace: true, deduplication: true) is { } unwritten)
                return unwritten;

            _documentProcessingService.PurifyDocument(single);
            if (await _foodService.UpdateFoodAsync(single.Id!, single, FoodWriteMode.Legacy, cancellationToken) is { } replaced)
                return V3Deduplicated(replaced.Id, replaced.SrvModified);
        }

        var createdRecords = await _foodService.CreateFoodAsync(
            foodRecords,
            FoodWriteMode.Legacy,
            cancellationToken
        );

        if (createdRecords is { Count: 0, Rejected: [{ Reason: var reason }, ..] })
            return CreateV3ErrorResponse(400, reason);

        _logger.LogDebug("Successfully created {Count} food records", createdRecords.Count());

        if (foodData.ValueKind == JsonValueKind.Array)
        {
            return StatusCode(201, createdRecords.Rejected.Count == 0 ? createdRecords.ToArray() : UploadEcho.InSubmittedOrder(createdRecords));
        }

        if (createdRecords.Invalidated is [var invalidated])
            return V3Deduplicated(invalidated.Id, srvModified: null);

        var created = createdRecords.FirstOrDefault()
            ?? throw new InvalidOperationException("The food create stored no document.");

        return V3Created(nameof(GetFoodById), created.Id);
    }

    /// <summary>
    /// Update a food record by ID with V3 format
    /// Nightscout V3 API requires date field validation before checking document existence
    /// </summary>
    /// <param name="id">Food ID to update</param>
    /// <param name="foodData">Updated food data as JSON</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200, "lastModified": ...}</c> on success</returns>
    /// <response code="400">The body is invalid, or changes a field the client may not modify, such as <c>isValid</c>.</response>
    [HttpPut("{id}")]
    [V3UploadDate]
    [Authorize]
    [RequireScope(Scope.FoodReadWrite)]
    [NightscoutEndpoint("/api/v3/food/{id}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(typeof(V3CreateResponse), 201)]
    [ProducesResponseType(410)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> UpdateFood(
        string id,
        [FromBody] JsonElement foodData,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "V3 food update endpoint requested for ID {Id} from {RemoteIpAddress}",
            id,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        // Nightscout V3 API validates common fields before checking if document exists
        // This includes the 'date' field which must be a number > MIN_TIMESTAMP (946684800000)
        var validationError = ValidateV3CommonFields(foodData);
        if (validationError != null)
        {
            return validationError;
        }

        Food? food;
        try
        {
            food = NightscoutJsonBody.ReadObject<Food>(foodData);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid JSON in V3 food update request for ID {Id}", id);
            throw new V3InvalidRequestException("Invalid request data");
        }

        if (food == null)
        {
            return CreateV3ErrorResponse(
                400,
                "Invalid request body",
                "Request body must contain valid food data"
            );
        }

        var stored = await _foods.GetFoodByIdAsync(id, cancellationToken);
        if (stored is null && food.IsValid == false)
            return ImmutableFieldRefusal("isValid");

        if (stored is not null
            && UnwrittenUpdateAnswer(V3Collection.Food, foodData, ToV3Document(stored, stored.Id), id, replace: true) is { } changed)
            return changed;

        if (ProcessFoodForCreation(food) is { } refused)
        {
            return refused;
        }

        _documentProcessingService.PurifyDocument(food);
        var updatedFood = await _foodService.UpdateFoodAsync(id, food, FoodWriteMode.Legacy, cancellationToken);

        if (updatedFood == null)
        {
            if (await IsErasedAsync(V3Collection.Food, id, cancellationToken)
                || (await _foods.GetFoodTombstonesAsync(id, cancellationToken)).Count > 0)
                return await FoodMissingAsync(id, cancellationToken);

            // Stored under the id its path names, as Nightscout does.
            food.Id = id;
            var created = await _foodService.CreateFoodAsync([food], FoodWriteMode.Legacy, cancellationToken);
            return V3Created(nameof(GetFoodById), created.First().Id);
        }

        _logger.LogDebug("Successfully updated food with ID {Id}", id);

        return V3Replaced();
    }

    /// <summary>
    /// Check if the request body is empty (Nightscout returns specific error for this)
    /// </summary>
    /// <param name="jsonData">The JSON data to check</param>
    /// <returns>True if the request body is empty</returns>
    private bool IsEmptyRequestBody(JsonElement jsonData)
    {
        if (jsonData.ValueKind == JsonValueKind.Undefined)
            return true;

        if (jsonData.ValueKind == JsonValueKind.Null)
            return true;

        if (jsonData.ValueKind == JsonValueKind.Object)
        {
            // Empty object {} is considered empty
            using var enumerator = jsonData.EnumerateObject();
            return !enumerator.MoveNext();
        }

        if (jsonData.ValueKind == JsonValueKind.Array)
        {
            // Empty array [] is considered empty
            return jsonData.GetArrayLength() == 0;
        }

        return false;
    }

    /// <summary>
    /// Delete a food record by ID
    /// </summary>
    /// <param name="id">Food ID to delete</param>
    /// <param name="permanent"><c>true</c> to erase the food rather than keep it as deleted.</param>
    /// <param name="tombstones">The tombstones of deleted documents.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <response code="200">The food was deleted, deleted again, or erased.</response>
    /// <response code="404">No food was stored under the id, or it was erased.</response>
    [HttpDelete("{id}")]
    [Authorize]
    [RequireScope(Scope.FoodReadWrite)]
    [NightscoutEndpoint("/api/v3/food/{id}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public Task<ActionResult> DeleteFood(
        string id,
        [FromQuery] string? permanent,
        [FromServices] ITombstoneStore tombstones,
        CancellationToken cancellationToken = default
    ) =>
        V3DeleteAsync(
            tombstones,
            V3Collection.Food,
            permanent,
            ct => _foodService.DeleteFoodAsync(id, ct),
            ct => _foods.GetFoodTombstonesAsync(id, ct),
            "Food not found",
            $"Food with ID '{id}' was not found",
            cancellationToken);

    /// <summary>
    /// Change the fields of a food that the body names, and leave the rest as they are.
    /// </summary>
    /// <param name="id">Food ID</param>
    /// <param name="patchData">The fields to set. An object or an array replaces the stored one whole.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><c>{"status": 200}</c> on success</returns>
    /// <response code="400">The body names no field, changes one the client may not modify, such as <c>date</c>, or cannot be read.</response>
    /// <response code="404">No food is stored under the ID.</response>
    /// <response code="410">The food was deleted.</response>
    [HttpPatch("{id}")]
    [Authorize]
    [RequireScope(Scope.FoodReadWrite)]
    [NightscoutEndpoint("/api/v3/food/{id}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(412)]
    [ProducesResponseType(typeof(V3ErrorResponse), 400)]
    [ProducesResponseType(typeof(V3ErrorResponse), 404)]
    [ProducesResponseType(410)]
    [ProducesResponseType(typeof(V3ErrorResponse), 422)]
    [ProducesResponseType(500)]
    [ErrorEnvelope]
    public async Task<ActionResult> PatchFood(
        string id,
        [FromBody] JsonElement patchData,
        CancellationToken cancellationToken = default
    )
    {
        if (EmptyBodyRefusal(patchData) is { } empty)
            return empty;

        if (await _foods.GetFoodByIdAsync(id, cancellationToken) is not { } stored)
            return await FoodMissingAsync(id, cancellationToken);

        if (UnwrittenUpdateAnswer(V3Collection.Food, patchData, ToV3Document(stored, stored.Id), id, replace: false) is { } unwritten)
            return unwritten;

        JsonMergePatch.ApplyClientPatch(stored, patchData);
        _documentProcessingService.SanitizeNamed(stored, JsonMergePatch.NamesOf(patchData));
        if (ProcessFoodForCreation(stored) is { } refused)
            return refused;

        return await _foodService.UpdateFoodAsync(id, stored, FoodWriteMode.Legacy, cancellationToken) is null
            ? await FoodMissingAsync(id, cancellationToken)
            : V3Patched();
    }

    private Task<ActionResult> FoodMissingAsync(string id, CancellationToken ct) =>
        V3MissingAsync(_foods.GetFoodTombstonesAsync(id, ct), "Food not found", $"Food with ID '{id}' was not found");

    /// <summary>The id of a food sent without one, the same for each time it is sent, so a repeat replaces it.</summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: Nightscout takes foods of one <c>date</c> for the same document. Here they are the same only
    /// with the same type and name, or a list sent with one date would keep its last food alone.
    /// </remarks>
    private static string DerivedId(JsonElement document, Food food) =>
        MongoObjectId.Derive($"v3/food\0{document.GetProperty("date").GetInt64()}\0{food.Type}\0{food.Name}");

    /// <summary>
    /// Fills what a v3 create or replace of a food may leave out, the id and the type.
    /// </summary>
    /// <param name="food">Food record to process</param>
    /// <returns>The 400 to answer when the record has no name; null otherwise</returns>
    private ActionResult? ProcessFoodForCreation(Food food)
    {
        if (string.IsNullOrEmpty(food.Id))
        {
            food.Id = MongoObjectId.NewObjectId();
        }

        if (string.IsNullOrEmpty(food.Type))
        {
            food.Type = "food";
        }

        if (food.Date is not null)
            food.UtcOffset ??= 0;

        return string.IsNullOrEmpty(food.Name)
            ? CreateV3ErrorResponse(400, "Invalid request data", "Food name is required")
            : null;
    }

    private static Food? ReadFood(JsonElement document) =>
        NightscoutJsonBody.ReadObject<Food>(document, (food, identifier) => food.Id = identifier);

    /// <summary>
    /// Parse create request from JsonElement for Food objects
    /// </summary>
    /// <param name="jsonElement">JsonElement containing food data (single object or array)</param>
    /// <returns>Collection of Food objects</returns>
    private List<Food> ParseCreateRequestFromJsonElement(JsonElement jsonElement)
    {
        try
        {
            return NightscoutJsonBody.ReadObjects(jsonElement, ReadFood) ?? [];
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse food data from JsonElement");
            throw new V3InvalidRequestException("Invalid request data");
        }
    }

}
