using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Foods;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Treatments;

/// <summary>
/// The food catalog of the tenant, each user's favorite foods, and the recently used foods of the
/// tenant. Create, read, update, and delete foods. Deleting a food can clear or remove the meal
/// attributions that reference it.
/// </summary>
/// <remarks>
/// Provides a V4-native (non-Nightscout-legacy) food catalog in addition to per-user
/// favorites and recently-used lists.
///
/// <b>Food catalog</b> (<c>/api/v4/foods</c>) — CRUD for <see cref="Food"/> records via <see cref="IFoodService"/>.
/// The catalog is shared and not user-scoped.
///
/// <b>Favorites / recents</b> — keyed by the authenticated subject ID via
/// <see cref="IUserFoodFavoriteService"/>, resolved through
/// <see cref="HttpContextExtensions.GetSubjectIdString"/>. Several principals authenticate with no
/// subject: a guest session (<c>SubjectId = null</c>, owner in <c>ActingAsSubjectId</c>), the
/// instance key, and the Development-mode auto-auth context. Keying a per-subject list on a shared
/// stand-in identity lets all of them read and mutate one another's rows, so none of these actions
/// accepts a stand-in.
///
/// Reads and writes diverge in how they refuse. The writes return 401. The reads must not: remote
/// codegen turns a 401 on a query into <c>redirect(302, /auth/login)</c> with only a share-host
/// exemption (<c>src/Web/remote-codegen.config.ts</c>), which would throw a guest onto a passkey
/// login it cannot complete. So <c>GetFavorites</c> returns an empty list — a subject-less caller
/// has no favorites of its own — and <c>GetRecentFoods</c> returns the full list, since recents are
/// tenant-wide and the subject only subtracts the caller's own favorites.
///
/// <c>GetFavorites</c> deliberately departs from the <see cref="AuthContext.EffectiveSubjectId"/>
/// convention, which would serve a guest the data owner's favorites. That choice is unresolved:
/// a default guest link holds <c>health.read</c>, which
/// <see cref="Scope.Normalize"/> expands to include <c>food.read</c>, so the scope gate does
/// not settle it either way.
///
/// <b>Attribution count</b> (<c>/{foodId}/attribution-count</c>) — reports how many carb intake
/// records reference a food, surfaced by <see cref="ITreatmentFoodService"/>. This count is used
/// to warn users before deleting a food that has meal attributions.
///
/// <b>Delete</b> (<c>DELETE /{foodId}</c>) — accepts an <c>attributionMode</c> query parameter:
/// <c>clear</c> (default) sets food references on attributions to <c>Other</c>;
/// <c>remove</c> deletes the attributions entirely.
/// </remarks>
/// <seealso cref="IFoodService"/>
/// <seealso cref="IUserFoodFavoriteService"/>
/// <seealso cref="ITreatmentFoodService"/>
/// <seealso cref="Food"/>
[ApiController]
[Tags("Treatments")]
[Route("api/v4/foods")]
[ClientPropertyName("foodsV4")]
public class FoodsController : ControllerBase, IWriteScopedController
{
    /// <summary>
    /// The OAuth scope every write action on this controller requires. The food catalog
    /// (<c>foods</c>) is the food category, and the V1 and V3 food write endpoints are gated with
    /// <c>food.readwrite</c>; the per-subject favorites list is the same category. The per-action
    /// <c>[Authorize]</c> alone is satisfied by read-only credentials such as a guest-link session.
    /// </summary>
    public string WriteScope => Scope.FoodReadWrite;

    private readonly IFoodRepository _foods;
    private readonly IUserFoodFavoriteService _favoriteService;
    private readonly ITreatmentFoodService _treatmentFoodService;
    private readonly IFoodService _foodService;
    private readonly ServedFoodNames? _foodNames;

    public FoodsController(
        IFoodRepository foods,
        IUserFoodFavoriteService favoriteService,
        ITreatmentFoodService treatmentFoodService,
        IFoodService foodService,
        ServedFoodNames? foodNames = null)
    {
        _foods = foods ?? throw new ArgumentNullException(nameof(foods));
        _favoriteService = favoriteService;
        _treatmentFoodService = treatmentFoodService;
        _foodService = foodService;
        _foodNames = foodNames;
    }

    #region Food Catalog (V4, non-legacy)

    /// <summary>
    /// List foods with optional filtering and pagination.
    /// This is a V4 endpoint (not Nightscout-legacy) used by the meal attribution UI.
    /// Without <c>count</c>, returns at most the maximum page size of records. <c>find</c> is free text matched against name, category and subcategory.
    /// </summary>
    /// <remarks>
    /// The picker and the food page ask for no <c>count</c> and render the whole catalog, so an
    /// absent <c>count</c> reads up to <see cref="V4ReadLimits.MaxPageSize"/> records rather than
    /// every row. <c>find</c> is free text matched against name, category, and subcategory.
    /// </remarks>
    [HttpGet]
    [RequireScope(Scope.FoodRead)]
    [RemoteQuery]
    [Authorize]
    [ProducesResponseType(typeof(Food[]), StatusCodes.Status200OK)]
    public async Task<ActionResult<Food[]>> GetFoods(
        [FromQuery] string? find = null,
        [FromQuery] int? count = null,
        [FromQuery] int? skip = null,
        CancellationToken ct = default)
    {
        var foods = await _foodService.GetFoodAsync(
            find,
            V4ReadLimits.ClampLimit(count ?? V4ReadLimits.MaxPageSize),
            V4ReadLimits.ClampOffset(skip ?? 0),
            ct);
        return Ok(foods.ToArray());
    }

    /// <summary>
    /// Get a single food by ID.
    /// </summary>
    [HttpGet("{foodId}")]
    [RequireScope(Scope.FoodRead)]
    [RemoteQuery]
    [Authorize]
    [ProducesResponseType(typeof(Food), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Food>> GetFood(string foodId, CancellationToken ct = default)
    {
        var food = await _foodService.GetFoodByIdAsync(foodId, ct);
        return food is null ? NotFound() : Ok(food);
    }

    /// <summary>
    /// Create a new food record.
    /// </summary>
    [HttpPost]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetFoods", "GetFavorites", "GetRecentFoods"])]
    [Authorize]
    [ProducesResponseType(typeof(Food), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<Food>> CreateFood([FromBody] Food food, CancellationToken ct = default)
    {
        if (await RejectNullQuickPickItemAsync(food, ct) is { } rejected)
            return rejected;

        var created = await _foodService.CreateNativeFoodAsync(food, ct);
        return StatusCode(StatusCodes.Status201Created, created);
    }

    /// <summary>
    /// Update an existing food record by ID.
    /// </summary>
    [HttpPut("{foodId}")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetFoods", "GetFood", "GetFavorites", "GetRecentFoods"])]
    [Authorize]
    [ProducesResponseType(typeof(Food), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Food>> UpdateFood(string foodId, [FromBody] Food food, CancellationToken ct = default)
    {
        if (await RejectNullQuickPickItemAsync(food, ct) is { } rejected)
            return rejected;

        var updated = await _foodService.UpdateFoodAsync(foodId, food, FoodWriteMode.Native, ct);
        return updated is null ? NotFound() : Ok(updated);
    }

    /// <summary>
    /// Checked here and not in <see cref="Validators.V4.FoodValidator"/>: the v1 food update binds the same type,
    /// and it stores a null item as sent.
    /// </summary>
    private async Task<ObjectResult?> RejectNullQuickPickItemAsync(Food food, CancellationToken ct) =>
        food.Foods is { } items ? await this.ValidateEachAsync(items, "Quick pick item", ct) : null;

    #endregion

    /// <summary>
    /// Get current user's favorite foods.
    /// </summary>
    [HttpGet("favorites")]
    [RequireScope(Scope.FoodRead)]
    [RemoteQuery]
    [Authorize]
    [ProducesResponseType(typeof(Food[]), StatusCodes.Status200OK)]
    public async Task<ActionResult<Food[]>> GetFavorites()
    {
        var userId = HttpContext.GetSubjectIdString();
        if (string.IsNullOrEmpty(userId))
        {
            return Ok(Array.Empty<Food>());
        }

        var favorites = await _favoriteService.GetFavoritesAsync(
            userId,
            HttpContext.RequestAborted
        );

        return Ok(favorites.ToArray());
    }

    /// <summary>
    /// Add a food to favorites.
    /// </summary>
    [HttpPost("{foodId}/favorite")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetFavorites"])]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> AddFavorite(string foodId)
    {
        var userId = HttpContext.GetSubjectIdString();
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        var foodKey = await _foods.ResolveFoodKeyAsync(foodId, HttpContext.RequestAborted);
        if (foodKey is not { } key)
        {
            return NotFound();
        }

        await _favoriteService.AddFavoriteAsync(
            userId,
            key,
            HttpContext.RequestAborted
        );

        return NoContent();
    }

    /// <summary>
    /// Remove a food from favorites.
    /// </summary>
    [HttpDelete("{foodId}/favorite")]
    [RequireDeclaredWriteScope]
    [RemoteCommand(Invalidates = ["GetFavorites"])]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> RemoveFavorite(string foodId)
    {
        var userId = HttpContext.GetSubjectIdString();
        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        var foodKey = await _foods.ResolveFoodKeyAsync(foodId, HttpContext.RequestAborted);
        if (foodKey is not { } key)
        {
            return NotFound();
        }

        await _favoriteService.RemoveFavoriteAsync(
            userId,
            key,
            HttpContext.RequestAborted
        );

        return NoContent();
    }

    /// <summary>
    /// Get recently used foods (excluding favorites).
    /// </summary>
    [HttpGet("recent")]
    [RequireScope(Scope.FoodRead)]
    [RemoteQuery]
    [Authorize]
    [ProducesResponseType(typeof(Food[]), StatusCodes.Status200OK)]
    public async Task<ActionResult<Food[]>> GetRecentFoods([FromQuery] int limit = 20)
    {
        limit = V4ReadLimits.ClampLimit(limit);


        // Recents are tenant-wide; the subject only subtracts the caller's own favorites, so a
        // subject-less caller gets the same list with nothing subtracted.
        var foods = await _favoriteService.GetRecentFoodsAsync(
            HttpContext.GetSubjectIdString(),
            limit,
            HttpContext.RequestAborted
        );

        return Ok(foods.ToArray());
    }

    /// <summary>
    /// Get how many meal attributions reference a specific food.
    /// </summary>
    [HttpGet("{foodId}/attribution-count")]
    [RequireScope(Scope.FoodRead)]
    [RemoteQuery]
    [Authorize]
    [ProducesResponseType(typeof(FoodAttributionCount), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FoodAttributionCount>> GetFoodAttributionCount(string foodId)
    {
        var foodKey = await _foods.ResolveFoodKeyAsync(foodId, HttpContext.RequestAborted);
        if (foodKey is not { } key)
        {
            return NotFound();
        }

        var count = await _treatmentFoodService.CountByFoodIdAsync(
            key,
            HttpContext.RequestAborted
        );

        return Ok(new FoodAttributionCount
        {
            FoodId = foodId,
            Count = count,
        });
    }

    /// <summary>
    /// Delete a food from the database, handling any meal attributions that reference it.
    /// </summary>
    /// <param name="foodId">The food ID to delete.</param>
    /// <param name="attributionMode">How to handle existing attributions: "clear" (default) sets them to Other, "remove" deletes them and needs treatments.readwrite.</param>
    [HttpDelete("{foodId}")]
    [RequireDeclaredWriteScope]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeleteFood(
        string foodId,
        [FromQuery] string attributionMode = "clear")
    {
        if (attributionMode == "remove"
            && !Scope.Satisfies(HttpContext.GetGrantedScopes(), Scope.TreatmentsReadWrite))
            return this.ForbiddenForScope(Scope.TreatmentsReadWrite);

        var foodKey = await _foods.ResolveFoodKeyAsync(foodId, HttpContext.RequestAborted);
        if (foodKey is not { } key)
        {
            return NotFound();
        }

        // Handle attributions before deleting the food
        Task<int> LeaveCarbsAsync() => attributionMode == "remove"
            ? _treatmentFoodService.DeleteByFoodIdAsync(key, HttpContext.RequestAborted)
            : _treatmentFoodService.ClearFoodReferencesByFoodIdAsync(key, HttpContext.RequestAborted);
        await (_foodNames?.AnnouncingFoodsAsync(LeaveCarbsAsync, HttpContext.RequestAborted) ?? LeaveCarbsAsync());

        // Delete the food itself
        await _foodService.DeleteFoodAsync(key.ToString(), HttpContext.RequestAborted);

        return NoContent();
    }
}
