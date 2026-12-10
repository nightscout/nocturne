using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Profiles;

/// <summary>
/// MyFitnessPal matching settings for the tenant. Read the settings, and save them.
/// </summary>
/// <seealso cref="IMyFitnessPalMatchingSettingsService"/>
[ApiController]
[System.ComponentModel.DisplayName("MyFitnessPal Settings")]
[Tags("Profiles")]
[Route("api/v4/connectors/myfitnesspal/settings")]
[RequireScope(Scope.TenantSettings)]
public class MyFitnessPalSettingsController : ControllerBase
{
    private readonly IMyFitnessPalMatchingSettingsService _settingsService;
    private readonly ILogger<MyFitnessPalSettingsController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="MyFitnessPalSettingsController"/>.
    /// </summary>
    /// <param name="settingsService">Service for MyFitnessPal matching settings persistence.</param>
    /// <param name="logger">Logger instance.</param>
    public MyFitnessPalSettingsController(
        IMyFitnessPalMatchingSettingsService settingsService,
        ILogger<MyFitnessPalSettingsController> logger
    )
    {
        _settingsService = settingsService;
        _logger = logger;
    }

    /// <summary>
    /// Get global MyFitnessPal matching settings.
    /// </summary>
    [HttpGet]
    [RemoteQuery]
    [Authorize]
    [ProducesResponseType(typeof(MyFitnessPalMatchingSettings), 200)]
    [ProducesResponseType(503)]
    public async Task<ActionResult<MyFitnessPalMatchingSettings>> GetMyFitnessPalSettings()
    {
        // Defaults served for a read that failed are what the settings form then saves back.
        // <see cref="SettingsReadFailure"/>.
        try
        {
            return Ok(await _settingsService.GetSettingsAsync(HttpContext.RequestAborted));
        }
        catch (Exception ex) when (SettingsReadFailure.Is(ex))
        {
            _logger.LogWarning(ex, "MyFitnessPal matching settings could not be read");
            return this.SettingsUnavailableProblem(
                "Settings could not be read and have not been changed. Try again."
            );
        }
    }

    /// <summary>
    /// Update global MyFitnessPal matching settings.
    /// </summary>
    [HttpPut]
    [RemoteCommand(Invalidates = [nameof(GetMyFitnessPalSettings)])]
    [Authorize]
    [ProducesResponseType(typeof(MyFitnessPalMatchingSettings), 200)]
    [ProducesResponseType(400)]
    public async Task<ActionResult<MyFitnessPalMatchingSettings>> SaveMyFitnessPalSettings(
        [FromBody] MyFitnessPalMatchingSettings settings
    )
    {
        if (settings == null)
        {
            return BadRequest();
        }

        var saved = await _settingsService.SaveSettingsAsync(
            settings,
            HttpContext.RequestAborted
        );
        return Ok(saved);
    }
}
