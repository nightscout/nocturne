using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Extensions;
using Nocturne.API.Filters;
using Nocturne.API.Helpers;
using Nocturne.API.Authorization;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Controllers.V1;

/// <summary>
/// Nightscout food: food records and quick picks. A client can list, read, create, update and delete food records.
/// </summary>
/// <remarks>
/// Implements the /api/v1/food/* endpoints from the legacy JavaScript implementation.
/// </remarks>
/// <seealso cref="IFoodRepository"/>
/// <seealso cref="IFoodService"/>
[ApiController]
[Tags("V1")]
[Route("api/v1/[controller]")]
[Authorize(Policy = PolicyNames.HasPermissions)]
[ErrorEnvelope]
public class FoodController : ControllerBase
{
    private readonly IFoodRepository _foodRepository;
    private readonly IFoodService _foodService;
    private readonly IDocumentProcessingService _documentProcessingService;
    private readonly ILogger<FoodController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="FoodController"/>.
    /// </summary>
    /// <param name="foodRepository">Repository for reading food records.</param>
    /// <param name="foodService">Service every food write goes through.</param>
    /// <param name="documentProcessingService">The rule a replaced food's strings are sanitized by.</param>
    /// <param name="logger">Logger instance.</param>
    public FoodController(
        IFoodRepository foodRepository,
        IFoodService foodService,
        IDocumentProcessingService documentProcessingService,
        ILogger<FoodController> logger
    )
    {
        _foodRepository = foodRepository;
        _foodService = foodService;
        _documentProcessingService = documentProcessingService;
        _logger = logger;
    }

    /// <summary>
    /// Get all food records (both food and quickpick types)
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Array of food records ordered by name/position</returns>
    [HttpGet]
    [NightscoutEndpoint("/api/v1/food")]
    [ProducesResponseType(typeof(Food[]), 200)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.FoodRead)]
    public async Task<ActionResult<Food[]>> GetFood(CancellationToken cancellationToken = default)
    {
        var foods = await _foodRepository.GetFoodAsync(cancellationToken);
        var foodList = foods.ToList();

        // Note: Nightscout V1 GET /api/v1/food DOES NOT support find query parameters
        // It ignores any query parameters and returns all foods
        // We match this behavior for parity

        // Sort by created_at to ensure consistent ordering (Nightscout uses insertion order)
        foodList = foodList.OrderBy(f => f.CreatedAt).ToList();

        _logger.LogDebug("Successfully retrieved {Count} food records", foodList.Count);

        // Set response headers for caching
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["Last-Modified"] = DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture);

        return Ok(foodList.ToArray());
    }

    /// <summary>
    /// Get regular food records only (type="food")
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Array of regular food records</returns>
    [HttpGet("regular")]
    [NightscoutEndpoint("/api/v1/food/regular")]
    [ProducesResponseType(typeof(Food[]), 200)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.FoodRead)]
    public async Task<ActionResult<Food[]>> GetRegularFood(
        CancellationToken cancellationToken = default
    )
    {
        var foods = await _foodRepository.GetFoodByTypeAsync("food", cancellationToken);
        var foodArray = foods.ToArray();

        _logger.LogDebug(
            "Successfully retrieved {Count} regular food records",
            foodArray.Length
        );

        // Set response headers for caching
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["Last-Modified"] = DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture);

        return Ok(foodArray);
    }

    /// <summary>
    /// Get quickpick food records only (type="quickpick" and hidden="false")
    /// Matches Nightscout's listquickpicks behavior which filters by hidden='false' and sorts by position
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Array of quickpick food records ordered by position</returns>
    [HttpGet("quickpicks")]
    [NightscoutEndpoint("/api/v1/food/quickpicks")]
    [ProducesResponseType(typeof(Food[]), 200)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.FoodRead)]
    public async Task<ActionResult<Food[]>> GetQuickPickFood(
        CancellationToken cancellationToken = default
    )
    {
        var foods = await _foodRepository.GetFoodByTypeAsync("quickpick", cancellationToken);

        // Nightscout's listquickpicks filters by hidden='false' (string in MongoDB)
        // Since we use boolean Hidden, filter where Hidden == false
        // Also sort by position ascending (Nightscout's sort({'position': 1}))
        var foodArray = foods
            .Where(f => !f.Hidden)
            .OrderBy(f => f.Position)
            .ToArray();

        _logger.LogDebug(
            "Successfully retrieved {Count} quickpick food records",
            foodArray.Length
        );

        // Set response headers for caching
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["Last-Modified"] = DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture);

        return Ok(foodArray);
    }

    /// <summary>
    /// Get a specific food record by ID
    /// </summary>
    /// <param name="id">Food record ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The food record with the specified ID</returns>
    [HttpGet("{id}")]
    [NightscoutEndpoint("/api/v1/food/:id")]
    [ProducesResponseType(typeof(Food), 200)]
    [ProducesResponseType(404)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    [RequireScope(Scope.FoodRead)]
    public async Task<ActionResult<Food>> GetFoodById(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Food by ID endpoint requested for ID: {Id} from {RemoteIpAddress}",
            LogText.Sanitize(id),
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        if (string.IsNullOrWhiteSpace(id))
        {
            _logger.LogWarning("Invalid food ID: {Id}", LogText.Sanitize(id));
            return BadRequest("Food ID cannot be null or empty");
        }

        var food = await _foodRepository.GetFoodByIdAsync(id, cancellationToken);
        if (food == null)
        {
            _logger.LogDebug("Food record not found with ID: {Id}", LogText.Sanitize(id));
            return NotFound();
        }

        _logger.LogDebug("Successfully retrieved food record with ID: {Id}", LogText.Sanitize(id));

        // Set response headers for caching
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["Last-Modified"] = DateTimeOffset.UtcNow.ToString("R", CultureInfo.InvariantCulture);

        return Ok(food);
    }

    /// <summary>
    /// Create new food records
    /// </summary>
    /// <param name="foods">Food records to create (can be single object or array)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Created food records with assigned IDs</returns>
    [HttpPost]
    [AcceptsFormBody]
    [Authorize]
    [RequireScope(Scope.FoodReadWrite)]
    [NightscoutEndpoint("/api/v1/food")]
    [ProducesResponseType(typeof(Food[]), 201)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    public async Task<ActionResult<Food[]>> CreateFood(
        [FromBody] JsonElement foods,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var foodsToCreate = NightscoutUploadBody.ReadObjects<Food>(foods);
            if (foodsToCreate is null)
            {
                _logger.LogWarning("Invalid JSON format for food records");
                return BadRequest("Invalid JSON format. Expected object or array of food records.");
            }

            if (LegacyDocumentId.RefusalOf(foods) is { } malformedId)
                return malformedId;

            if (foodsToCreate.Count == 0)
            {
                return NightscoutJsonBody.IsEmptyUpload(foods)
                    ? Ok(Array.Empty<Food>())
                    : BadRequest("No food records provided");
            }

            if (Prepare(foodsToCreate) is { } refused)
                return refused;

            var createdFoods = await _foodService.CreateFoodAsync(
                foodsToCreate,
                FoodWriteMode.Legacy,
                cancellationToken
            );

            _logger.LogDebug("Successfully created {Count} food records", createdFoods.Count);

            // Set response headers
            Response.Headers["Location"] = $"/api/v1/food";

            // Nightscout returns 200 OK for POST, not 201 Created
            return Ok(createdFoods.Rejected.Count == 0 ? createdFoods.ToArray() : UploadEcho.InSubmittedOrder(createdFoods));
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid JSON in create food request");
            return BadRequest("Invalid JSON format");
        }
    }

    /// <summary>
    /// Update an existing food record by ID
    /// </summary>
    /// <param name="id">Food record ID to update</param>
    /// <param name="food">Updated food data</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Updated food record</returns>
    [HttpPut("{id}")]
    [AcceptsFormBody]
    [Authorize]
    [RequireScope(Scope.FoodReadWrite)]
    [NightscoutEndpoint("/api/v1/food/:id")]
    [ProducesResponseType(typeof(Food), 200)]
    [ProducesResponseType(404)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    public async Task<ActionResult<Food>> UpdateFood(
        string id,
        [FromBody] Food food,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Update food endpoint requested for ID: {Id} from {RemoteIpAddress}",
            LogText.Sanitize(id),
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        if (string.IsNullOrWhiteSpace(id))
        {
            _logger.LogWarning("Invalid food ID: {Id}", LogText.Sanitize(id));
            return BadRequest("Food ID cannot be null or empty");
        }

        if (food == null)
        {
            _logger.LogWarning("Food data is null for update");
            return BadRequest("Food data cannot be null");
        }

        // Ensure the food has the correct ID
        food.Id = id;

        // Validate type
        if (food.Type != "food" && food.Type != "quickpick")
        {
            return BadRequest(
                $"Invalid food type: '{food.Type}'. Must be 'food' or 'quickpick'."
            );
        }

        // Validate required fields
        if (string.IsNullOrWhiteSpace(food.Name))
        {
            return BadRequest("Food name is required");
        }

        food.ApplyUnitAndGiDefaults();
        _documentProcessingService.PurifyDocument(food);

        var updatedFood = await _foodService.UpdateFoodAsync(id, food, FoodWriteMode.Legacy, cancellationToken);
        if (updatedFood == null)
        {
            _logger.LogDebug("Food record not found for update with ID: {Id}", LogText.Sanitize(id));
            return NotFound();
        }

        _logger.LogDebug("Successfully updated food record with ID: {Id}", LogText.Sanitize(id));

        return Ok(updatedFood);
    }

    /// <summary>
    /// Save one food or an array of them: each replaces the food its <c>_id</c> names, and is created when none is
    /// stored under that id or it has none.
    /// </summary>
    /// <param name="foods">Food records to save (can be single object or array)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The saved food records, as an array for a single object too</returns>
    [HttpPut]
    [AcceptsFormBody]
    [Authorize]
    [RequireScope(Scope.FoodReadWrite)]
    [NightscoutEndpoint("/api/v1/food")]
    [ProducesResponseType(typeof(Food[]), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    public async Task<ActionResult<Food[]>> SaveFood(
        [FromBody] JsonElement foods,
        CancellationToken cancellationToken = default
    )
    {
        List<Food>? toSave;
        try
        {
            toSave = NightscoutUploadBody.ReadObjects<Food>(foods);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Invalid JSON in save food request");
            return BadRequest("Invalid JSON format");
        }

        if (toSave is null)
            return BadRequest("Invalid JSON format. Expected object or array of food records.");
        if (LegacyDocumentId.RefusalOf(foods) is { } malformedId)
            return malformedId;
        if (toSave.Count == 0)
            return NightscoutJsonBody.IsEmptyUpload(foods) ? Ok(Array.Empty<Food>()) : BadRequest("No food records provided");
        if (Prepare(toSave) is { } refused)
            return refused;

        var saved = new List<Food>(toSave.Count);
        foreach (var food in toSave)
            saved.Add(await SaveAsync(food, cancellationToken));

        return Ok(saved.ToArray());
    }

    /// <remarks>
    /// The id is looked up as a delete looks it up, which finds a food by the id v3 serves for it too; a create would
    /// store a copy beside that food. A food sent with <c>isValid: false</c> is a delete, which the create does.
    /// </remarks>
    private async Task<Food> SaveAsync(Food food, CancellationToken cancellationToken)
    {
        if (food is { Id: { Length: > 0 } id, IsValid: not false })
        {
            _documentProcessingService.PurifyDocument(food);
            if (await _foodService.UpdateFoodAsync(id, food, FoodWriteMode.Legacy, cancellationToken) is { } updated)
                return updated;
        }

        return (await _foodService.CreateFoodAsync([food], FoodWriteMode.Legacy, cancellationToken)).Single();
    }

    /// <summary>
    /// Fills what a food may leave out. The answer is the 400 for a type that is neither a food nor a quickpick, or
    /// null when there is none.
    /// </summary>
    private BadRequestObjectResult? Prepare(IEnumerable<Food> foods)
    {
        foreach (var food in foods)
        {
            if (string.IsNullOrWhiteSpace(food.Type))
                food.Type = "food";
            if (food.Type != "food" && food.Type != "quickpick")
                return BadRequest($"Invalid food type: '{food.Type}'. Must be 'food' or 'quickpick'.");

            food.ApplyUnitAndGiDefaults();
        }

        return null;
    }

    /// <summary>
    /// Delete a food record by ID
    /// </summary>
    /// <param name="id">Food record ID to delete</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An empty object, whether or not a food was stored under the id</returns>
    [HttpDelete("{id}")]
    [Authorize]
    [RequireScope(Scope.FoodReadWrite)]
    [NightscoutEndpoint("/api/v1/food/:id")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    public async Task<ActionResult> DeleteFood(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        if (!LegacyDocumentId.IsValid(id))
            return LegacyDocumentId.Refusal(id);

        await _foodService.DeleteFoodAsync(id, cancellationToken);

        return Ok(new { });
    }

    /// <summary>
    /// Bulk delete food records by filter query
    /// Compatible with Nightscout's DELETE /api/v1/food?find[field]=value
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Empty object for parity with Nightscout</returns>
    [HttpDelete]
    [Authorize]
    [RequireScope(Scope.FullAccess)]
    [NightscoutEndpoint("/api/v1/food")]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(500)]
    public async Task<ActionResult> DeleteFoodByFilter(
        CancellationToken cancellationToken = default
    )
    {
        var find = LegacyFindQueryString.Resolve(HttpContext?.Request, boundFind: null);
        var query = FindQuery.Parse(find);

        if (query.IsEmpty)
        {
            _logger.LogWarning("Bulk delete requested without find query - this is dangerous");
            return BadRequest(
                "Find query parameter is required for bulk delete to prevent accidental data loss"
            );
        }

        if (Food.FindRefusal(query) is { } refusal)
        {
            _logger.LogWarning("Bulk delete food refused: the find names a condition it cannot apply");
            return BadRequest(refusal);
        }

        var deletedCount = await _foodService.BulkDeleteFoodAsync(find, cancellationToken);

        _logger.LogDebug("Deleted {Count} food records matching filter: {Query}", deletedCount, LogText.Sanitize(find));

        return Ok(new { });
    }
}
