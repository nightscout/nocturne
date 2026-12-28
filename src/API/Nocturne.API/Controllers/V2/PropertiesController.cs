using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Configuration;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models.Authorization;
using OpenApi.Remote.Attributes;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.API.Controllers.V2;

/// <summary>
/// Nightscout properties: client properties and settings, such as IOB, COB, basal rates and sensor ages. A client
/// can read all properties, or one property by path.
/// </summary>
/// <remarks>
/// Implements the legacy /api/v2/properties endpoints with 1:1 backwards compatibility.
///
/// Both actions require only <c>glucose.read</c>, while the assembled response carries values
/// derived from other categories: IOB and COB from boluses and carbs (treatments), basal rates and
/// ratios from the active profile (therapy), and cannula/sensor/insulin ages from device data.
/// A <c>glucose.read</c> grant therefore reads across those categories here. This is narrower than
/// what shipped before per-action scope gating, when any non-empty permission trie sufficed, and is
/// the accepted position for now. Closing it means filtering by category inside
/// <c>PropertiesService.BuildSandboxPropertiesAsync(ct, requested)</c>, which already skips building
/// properties that were not requested and is the natural place to also skip the ones the caller has
/// no scope for. The same narrowing applies to <see cref="DDataController"/>,
/// <see cref="SummaryController"/> and <see cref="V1.PebbleController"/>.
/// </remarks>
/// <seealso cref="IPropertiesService"/>
[ApiController]
[Tags("V2")]
[Route("api/v2/properties")]
[Produces("application/json")]
[ClientPropertyName("v2Properties")]
[Authorize(Policy = PolicyNames.HasPermissions)]
[ErrorEnvelope]
public class PropertiesController : ControllerBase
{
    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Converters = { new FiniteDoubleConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { NightscoutJsonOptions.ExcludeNocturneOnlyProperties },
        },
    };

    private readonly IPropertiesService _propertiesService;

    /// <summary>
    /// Initializes a new instance of <see cref="PropertiesController"/>.
    /// </summary>
    /// <param name="propertiesService">Service for assembling client properties and plugin data.</param>
    public PropertiesController(IPropertiesService propertiesService)
    {
        _propertiesService = propertiesService;
    }

    /// <summary>
    /// Get all client properties and settings
    /// Returns comprehensive properties structure containing plugin data, settings, and computed values
    /// </summary>
    /// <param name="pretty">Format JSON with indentation for readability, for any value but an empty one, as Nightscout does</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Complete properties structure for current state</returns>
    /// <response code="200">Returns the properties structure</response>
    /// <response code="500">If there was an internal server error</response>
    [HttpGet]
    [ProducesResponseType(typeof(Dictionary<string, object>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [RequireScope(Scope.GlucoseRead)]
    public async Task<ActionResult<Dictionary<string, object>>> GetAllProperties(
        [FromQuery] string? pretty = null,
        CancellationToken cancellationToken = default
    )
    {
        var properties = await _propertiesService.GetAllPropertiesAsync(cancellationToken);

        if (!string.IsNullOrEmpty(pretty))
        {
            return Content(JsonSerializer.Serialize(properties, PrettyOptions), "application/json");
        }

        return Ok(properties);
    }

    /// <summary>
    /// Get specific properties by names (comma-separated)
    /// Supports paths like /prop1 or /prop1,prop3 to get only specific properties
    /// </summary>
    /// <param name="propertyPath">Comma-separated list of property names to retrieve</param>
    /// <param name="pretty">Format JSON with indentation for readability, for any value but an empty one, as Nightscout does</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Selected properties</returns>
    /// <response code="200">Returns the selected properties</response>
    /// <response code="400">If property names are invalid</response>
    /// <response code="500">If there was an internal server error</response>
    [HttpGet("{*propertyPath}")]
    [ProducesResponseType(typeof(Dictionary<string, object>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [RequireScope(Scope.GlucoseRead)]
    public async Task<ActionResult<Dictionary<string, object>>> GetSpecificProperties(
        string propertyPath,
        [FromQuery] string? pretty = null,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(propertyPath))
        {
            return BadRequest(new { error = "Property path cannot be empty" });
        }

        // Split the path by commas and filter out empty segments
        var segments = propertyPath
            .Split('/')
            .Where(segment => !string.IsNullOrEmpty(segment))
            .ToList();

        if (!segments.Any())
        {
            return BadRequest(new { error = "No valid property names provided" });
        }

        // If there's only one segment, split by comma for multiple properties
        var propertyNames =
            segments.Count == 1
                ? segments[0].Split(',').Where(name => !string.IsNullOrWhiteSpace(name))
                : segments;

        var properties = await _propertiesService.GetPropertiesAsync(
            propertyNames,
            cancellationToken
        );

        if (!string.IsNullOrEmpty(pretty))
        {
            return Content(JsonSerializer.Serialize(properties, PrettyOptions), "application/json");
        }

        return Ok(properties);
    }
}
