using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Treatments;

/// <summary>
/// Food entries imported from connected third-party health apps. Import a batch of food entries
/// into the tenant. Meal match suggestions from the import go to the signed-in user.
/// </summary>
/// <remarks>
/// Connector food entries are raw nutritional records imported from third-party health apps
/// (e.g. MyFitnessPal, Glooko) via their respective connector pipelines. They are distinct from
/// the V4 food catalog (<see cref="FoodsController"/>) and are processed into candidate meal
/// match suggestions by <see cref="IMealMatchingService"/> (see <see cref="MealMatchingController"/>).
///
/// The <c>POST /import</c> endpoint is authenticated and delegates to
/// <see cref="IConnectorFoodEntryService.ImportAsync"/> with the current subject ID.
/// </remarks>
/// <seealso cref="IConnectorFoodEntryService"/>
/// <seealso cref="ConnectorFoodEntry"/>
/// <seealso cref="MealMatchingController"/>
[ApiController]
[Tags("Treatments")]
[Route("api/v4/connector-food-entries")]
public class ConnectorFoodEntriesController : ControllerBase
{
    private readonly IConnectorFoodEntryService _connectorFoodEntryService;

    public ConnectorFoodEntriesController(IConnectorFoodEntryService connectorFoodEntryService)
    {
        _connectorFoodEntryService = connectorFoodEntryService;
    }

    /// <summary>
    /// Import connector food entries, at most 1,000 in one request.
    /// </summary>
    [HttpPost("import")]
    [Authorize]
    [RequireScope(Scope.FoodReadWrite)]
    [ProducesResponseType(typeof(ConnectorFoodEntry[]), 200)]
    public async Task<ActionResult<ConnectorFoodEntry[]>> ImportEntries(
        [FromBody] ConnectorFoodEntryImport[] imports
    )
    {
        if (imports == null || imports.Length == 0)
        {
            return Ok(Array.Empty<ConnectorFoodEntry>());
        }

        if (this.ValidateBulkSize(imports, "Food entry", "food entries") is { } oversized)
        {
            return oversized;
        }

        if (await this.ValidateEachAsync(imports, "Food entry", HttpContext.RequestAborted) is { } rejected)
        {
            return rejected;
        }

        // Import is tenant-scoped; the subject only targets the meal-match suggestions raised off
        // the imported entries. A subject-less caller raises none rather than filing them under a
        // shared stand-in identity that every other subject-less caller also resolves to.
        var userId = HttpContext.GetSubjectIdString();

        var results = await _connectorFoodEntryService.ImportAsync(
            userId,
            imports,
            HttpContext.RequestAborted
        );

        return Ok(results.ToArray());
    }
}
