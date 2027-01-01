using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Utilities;
using OpenApi.Remote.Attributes;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Connectors;

/// <summary>
/// Connector configuration. Read a connector's settings, schema and effective values, update them,
/// store its secrets, verify it, and turn it on or off. Deleting a connector's configuration
/// removes its settings and secrets.
/// </summary>
/// <remarks>
/// Uses standard API authentication; every action except the schema needs <c>connectors.read</c>
/// to read or <c>connectors.readwrite</c> to change. <c>tenant.settings</c> satisfies both, and the
/// built-in Caretaker role holds <c>connectors.readwrite</c>. A caller without <c>tenant.settings</c>
/// is held to <see cref="DelegatedConfigurationGuard"/> and makes no credential from a saved secret
/// (<see cref="ConnectorSecretSaver.MayAdopt"/>).
/// </remarks>
/// <seealso cref="IConnectorConfigurationService"/>
[ApiController]
[System.ComponentModel.DisplayName("Connector Configuration")]
[Tags("Connectors")]
[Route("api/v4/connectors/config")]
[Authorize]
// Connector configuration names the host the server will fetch from, and connector status
// reports what happened, so these endpoints let their caller aim a request at any host the server
// can reach (link-local addresses excepted) and read the result. That is for a member who sets up
// the site's data sources, not an anonymous visitor: the demo's account is shared and obtainable
// without signing up. A permission gate would not do — the demo member holds tenant.settings.
[DenyDemoSubject]
// Every action but the schema, which describes a connector's declared fields and holds no tenant
// state, requires a connector scope. Repeated per action rather than declared on the class because
// the schema route is [AllowAnonymous], and an authorization filter on the class would run for it
// regardless.
public class ConfigurationController : ControllerBase
{
    private readonly IConnectorConfigurationService _configService;
    private readonly IConnectorConfigurationGuard _guard;
    private readonly ILogger<ConfigurationController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="ConfigurationController"/>.
    /// </summary>
    /// <param name="configService">Service for connector configuration storage and retrieval.</param>
    /// <param name="guard">Judges what a guarded caller may save over a stored configuration.</param>
    /// <param name="logger">Logger instance.</param>
    public ConfigurationController(
        IConnectorConfigurationService configService,
        IConnectorConfigurationGuard guard,
        ILogger<ConfigurationController> logger)
    {
        _configService = configService;
        _guard = guard;
        _logger = logger;
    }

    /// <summary>
    /// Gets the configuration for a specific connector.
    /// Returns runtime configuration only (secrets are not included), with each address in its shown form
    /// (<see cref="ConnectorAddresses"/>). An address that does not decrypt is blank and named in
    /// <see cref="ConnectorConfigurationResponse.UnreadableAddresses"/>.
    /// </summary>
    /// <param name="connectorName">The connector name (e.g., "Dexcom", "Glooko")</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Configuration response or 404 if not found</returns>
    [HttpGet("{connectorName}")]
    [RemoteQuery]
    [RequireScope(Scope.ConnectorsRead)]
    [ProducesResponseType(typeof(ConnectorConfigurationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ConnectorConfigurationResponse>> GetConfiguration(
        string connectorName,
        CancellationToken ct)
    {
        _logger.LogDebug("Getting configuration for connector {ConnectorName}", LogText.Sanitize(connectorName));

        var stored = await _configService.GetStoredAsync(connectorName, ct);
        if (stored is not { Response: var config })
        {
            return Problem(detail: $"No configuration found for connector '{LogText.Quote(connectorName)}'", statusCode: StatusCodes.Status404NotFound, title: "Not Found");
        }

        var lockedKeys = await LockedKeysAsync(connectorName, stored, ct);
        config = await WithoutUnusableKeysAsync(connectorName, config, ct);
        config.Configuration = (await AddressesAsync(connectorName, ct)).Shown(config.Configuration);
        config.LockedKeys = lockedKeys;
        return Ok(config);
    }

    /// <summary>
    /// Whether <see cref="DelegatedConfigurationGuard"/> holds the caller: a delegated credential, or
    /// a caller who may set up data sources but not change the site's settings.
    /// </summary>
    private bool IsGuarded() =>
        RequireInteractiveSessionAttribute.Refuses(HttpContext) || !HttpContext.HasScope(Scope.TenantSettings);

    private async Task<IReadOnlyList<string>> LockedKeysAsync(
        string connectorName, StoredConnectorConfiguration stored, CancellationToken ct) =>
        IsGuarded() ? await _guard.GetGuardedKeysAsync(connectorName, stored, ct) : [];

    /// <summary>
    /// Drops the stored keys the connector's configuration type does not bind, and the bound keys
    /// whose stored value does not convert, so a client that sends the document back is not refused
    /// for what an earlier save stored. Readers on the server still see the whole stored document.
    /// </summary>
    private async Task<ConnectorConfigurationResponse> WithoutUnusableKeysAsync(
        string connectorName,
        ConnectorConfigurationResponse config,
        CancellationToken ct)
    {
        var known = await _configService.GetBoundKeysAsync(connectorName, ct);
        if (known is null || JsonNode.Parse(config.Configuration.RootElement.GetRawText()) is not JsonObject stored)
            return config;

        var unbindable = ConnectorConfigurationBinder.UnbindableKeys(known, config.Configuration.RootElement).ToHashSet();
        foreach (var key in stored.Select(property => property.Key)
            .Where(key => IsUnknownKey(key, known) || unbindable.Contains(ConnectorEnabledKey.Matches(key) ? "enabled" : key))
            .ToList())
            stored.Remove(key);

        config.Configuration = JsonDocument.Parse(stored.ToJsonString());
        return config;
    }

    private async Task<ConnectorAddresses> AddressesAsync(string connectorName, CancellationToken ct)
    {
        var schema = await _configService.GetSchemaAsync(connectorName, ct);
        return ConnectorAddresses.Of(schema);
    }

    private static string UnbindableMessage(string key, Type type, JsonElement root)
    {
        var enumType = Nullable.GetUnderlyingType(type) ?? type;
        if (!enumType.IsEnum)
            return $"Field '{key}' has invalid type";

        var names = string.Join(", ", Enum.GetNames(enumType));
        var sent = root.EnumerateObject().First(p => (ConnectorEnabledKey.Matches(p.Name) ? "enabled" : p.Name) == key).Value;
        return sent.ValueKind == JsonValueKind.String
            ? $"Field '{key}' value '{LogText.Quote(sent.GetString())}' is not one of: {names}"
            : $"Field '{key}' must be one of: {names}";
    }

    private static bool IsUnknownKey(string key, IReadOnlyDictionary<string, Type> known) =>
        !known.ContainsKey(key) && !ConnectorEnabledKey.Matches(key);

    /// <summary>
    /// Gets the JSON Schema for a connector's configuration.
    /// Schema is generated from the connector's configuration class attributes.
    /// This endpoint is public since schema is just metadata, not sensitive data.
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>JSON Schema document</returns>
    [HttpGet("{connectorName}/schema")]
    [RemoteQuery]
    [AllowAnonymous]
    [ProducesResponseType(typeof(JsonDocument), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<JsonDocument>> GetSchema(
        string connectorName,
        CancellationToken ct)
    {
        _logger.LogDebug("Getting schema for connector {ConnectorName}", LogText.Sanitize(connectorName));

        if (RefuseUnknownConnector(connectorName) is { } unknown)
        {
            return unknown;
        }

        var schema = await _configService.GetSchemaAsync(connectorName, ct);
        return Ok(schema);
    }

    /// <summary>
    /// Gets the effective configuration for a connector: the non-secret runtime values resolved
    /// from stored configuration and environment variables. Secret values (passwords, tokens) are
    /// excluded, but the result includes non-secret account identifiers such as the connector
    /// account username or email. An address holds only its shown form
    /// (<see cref="ConnectorAddresses"/>).
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Dictionary of property names to effective values</returns>
    [HttpGet("{connectorName}/effective")]
    [RemoteQuery]
    [RequireScope(Scope.ConnectorsRead)]
    [ProducesResponseType(typeof(Dictionary<string, object?>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<Dictionary<string, object?>>> GetEffectiveConfiguration(
        string connectorName,
        CancellationToken ct)
    {
        _logger.LogDebug("Getting effective configuration for connector {ConnectorName}", LogText.Sanitize(connectorName));

        if (RefuseUnknownConnector(connectorName) is { } unknown)
        {
            return unknown;
        }

        var effectiveConfig = await _configService.GetEffectiveConfigurationAsync(connectorName, ct);
        if (effectiveConfig == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = $"Connector '{LogText.Quote(connectorName)}' is not available or not running"
            });
        }

        return Ok(effectiveConfig);
    }

    /// <summary>
    /// Saves or updates runtime configuration for a connector.
    /// Only properties marked with [RuntimeConfigurable] are accepted.
    /// Validates the configuration against the connector's schema before saving. A value the
    /// connector sends in a request header is saved without the whitespace around it, and refused
    /// when no header carries what remains (<see cref="ConnectorHeaderValue"/>). An address the
    /// configuration leaves out keeps its stored value (<see cref="ConnectorAddresses"/>), and the
    /// saved configuration is returned with each address in its shown form. An address with anything
    /// after its origin is refused while secret encryption is not configured
    /// (<see cref="IConnectorConfigurationService.SaveConfigurationAsync"/>). A required field may be left
    /// out when <see cref="GetEffectiveConfiguration"/> gives it a value and none is stored. A save that would keep
    /// an unreadable address without ciphertext, or a required address that does not decrypt, is
    /// refused. An optional address that does not decrypt keeps its ciphertext when omitted, so it
    /// reads again if the earlier key returns; a blank clears it.
    /// Refused for Google Health, whose options are saved by the Google Health endpoint. A delegated
    /// credential, and a caller without <c>tenant.settings</c>, is refused the changes
    /// <see cref="DelegatedConfigurationGuard"/> lists. On a server with several sites, a save by a platform
    /// administrator with an address on the server's private network is refused with the code
    /// <see cref="ApprovedAddresses.NotApprovedCode"/> and the <c>origins</c> it has to approve, until
    /// <paramref name="approvedOrigins"/> names them.
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="configuration">Configuration values as JSON</param>
    /// <param name="approvedOrigins">The private addresses the connector may use, each a scheme, host and port</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The saved configuration</returns>
    [HttpPut("{connectorName}")]
    [RemoteCommand(Invalidates = ["GetConfiguration", "GetAllConnectorStatus", "Services_GetConnectorCapabilities"])]
    [RequireScope(Scope.ConnectorsReadWrite)]
    [ProducesResponseType(typeof(ConnectorConfigurationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ConnectorConfigurationResponse>> SaveConfiguration(
        string connectorName,
        [FromBody] JsonDocument configuration,
        [FromQuery] string[]? approvedOrigins,
        CancellationToken ct)
    {
        var modifiedBy = User.Identity?.Name ?? "api";
        _logger.LogInformation("Saving configuration for connector {ConnectorName} by {ModifiedBy}",
            LogText.Sanitize(connectorName), modifiedBy);

        if (IsGrantDrivenConnector(connectorName))
        {
            return SetsEnabled(configuration) ? RefuseGrantDrivenEnabled() : RefuseGrantDrivenConfiguration();
        }

        if (RefuseUnknownConnector(connectorName) is { } unknown)
        {
            return unknown;
        }

        // Somebody else may write the row after the change is judged; it is then judged again.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (await SaveJudgedAsync(connectorName, configuration, approvedOrigins ?? [], modifiedBy, ct) is { } result)
                return result;
        }

        return Problem(
            detail: "The connector was changed at the same time. Try again.",
            statusCode: StatusCodes.Status409Conflict, title: "Conflict");
    }

    /// <summary>One pass of <see cref="SaveConfiguration"/>; null when the row was written since the pass read it.</summary>
    private async Task<ActionResult<ConnectorConfigurationResponse>?> SaveJudgedAsync(
        string connectorName, JsonDocument configuration, string[] approvedOrigins, string modifiedBy, CancellationToken ct)
    {
        var addresses = await AddressesAsync(connectorName, ct);
        var stored = await _configService.GetStoredAsync(connectorName, ct);
        var unreadable = stored?.Unreadable ?? [];
        var keptUnreadable = addresses.Kept(configuration, stored?.Response.UnreadableAddresses ?? []);
        if (keptUnreadable.Where(key => addresses.IsRequired(key)
                || !unreadable.Any(address => address.Key == key)).ToList() is [_, ..] refusedAddresses)
        {
            _logger.LogWarning("Refused configuration for connector {ConnectorName}: the stored {Fields} do not decrypt",
                LogText.Sanitize(connectorName), string.Join(", ", refusedAddresses));
            return this.ProblemWithCode(
                AddressUnreadableCode,
                $"Nocturne cannot read the stored address in {string.Join(", ", refusedAddresses)}. Enter the full address again.",
                StatusCodes.Status400BadRequest,
                "Bad Request");
        }

        var carried = unreadable.Where(address => keptUnreadable.Contains(address.Key)).ToList();

        configuration = addresses.WithStored(configuration, stored?.Response.Configuration);
        if (ConnectorMetadataService.GetConfigurationTypeByConnectorId(connectorName) is { } configType)
            configuration = ConnectorConfigurationBinder.WithHeaderValuesTrimmed(configType, configuration);

        var validationErrors = await ValidateConfigurationAsync(
            connectorName, configuration, new Lazy<Task<JsonDocument?>>(Task.FromResult(stored?.Response.Configuration)), ct);
        if (validationErrors.Count > 0)
        {
            _logger.LogWarning("Configuration validation failed for connector {ConnectorName}: {Errors}",
                LogText.Sanitize(connectorName), string.Join(", ", validationErrors.Select(error => error.Message)));
            return ValidationRefusal(validationErrors);
        }

        var guarded = IsGuarded();
        if (guarded
            && await _guard.GetGuardedRefusalsAsync(connectorName, configuration, stored, ct) is [_, ..] refused)
        {
            _logger.LogWarning("Refused a guarded change to {Fields} on connector {ConnectorName}",
                string.Join(", ", refused), LogText.Sanitize(connectorName));
            if (RequireInteractiveSessionAttribute.IsHandedOff(HttpContext))
                return RequireInteractiveSessionAttribute.SignInRequired(HttpContext);
            return this.ProblemWithCode(
                DelegatedChangeRefusedCode,
                $"Only a member who can change this site's settings, at their own sign-in, can change {string.Join(", ", refused)}." +
                (refused.Any(addresses.Contains) ? await WhyTheAddressIsLockedAsync(connectorName, configuration, ct) : ""),
                StatusCodes.Status403Forbidden);
        }

        if (await _configService.GetOriginsToApproveAsync(connectorName, configuration, stored, ct) is [_, ..] toApprove
            && toApprove.Except(ApprovedAddresses.Origins(approvedOrigins), StringComparer.OrdinalIgnoreCase).ToList() is [_, ..] open)
        {
            _logger.LogInformation("Asked for an approval of {Origins} on connector {ConnectorName}",
                string.Join(", ", open), LogText.Sanitize(connectorName));
            return this.NotApproved(open, "To approve it, send the save again and name it in approvedOrigins.");
        }

        StoredConnectorConfiguration? saved;
        try
        {
            saved = guarded
                ? await _configService.SaveConfigurationUnchangedAsync(connectorName, configuration, stored, modifiedBy, carried, approvedOrigins, ct)
                : await _configService.SaveConfigurationAsync(connectorName, configuration, modifiedBy, carried, approvedOrigins, ct);
        }
        catch (SecretEncryptionNotConfiguredException ex)
        {
            _logger.LogWarning(ex, "Refused configuration for connector {ConnectorName}: encryption not configured", LogText.Sanitize(connectorName));
            return this.ProblemWithCode(
                AddressNeedsEncryptionCode,
                "Nocturne cannot save an address with a path, a query or a user name until secret encryption is configured.",
                StatusCodes.Status400BadRequest,
                "Bad Request");
        }

        if (saved is null)
            return null;

        var lockedKeys = await LockedKeysAsync(connectorName, saved, ct);
        var result = saved.Response;
        result.Configuration = addresses.Shown(result.Configuration);
        result.LockedKeys = lockedKeys;
        return Ok(result);
    }

    /// <summary>
    /// What a guarded caller whose address was refused can do instead, or that the server's settings lock
    /// it. Setting the connector up again helps only when the same save is allowed with nothing stored.
    /// </summary>
    private async Task<string> WhyTheAddressIsLockedAsync(string connectorName, JsonDocument configuration, CancellationToken ct)
    {
        if (await _guard.IsGuardedByTheInstanceAsync(connectorName, ct))
            return " The settings of this server already hold a secret or send records for this connector.";

        return (await _guard.GetGuardedRefusalsAsync(connectorName, configuration, stored: null, ct)).Count == 0
            ? " To use another address, delete the connector and set it up again: it then holds no secret until one is saved."
            : "";
    }

    /// <summary>
    /// The problem code of a save <see cref="DelegatedConfigurationGuard"/> refuses to a guarded
    /// caller.
    /// </summary>
    public const string DelegatedChangeRefusedCode = "connector_change_needs_own_sign_in";

    /// <summary>
    /// The problem code of a save that would keep an address with missing ciphertext or a required
    /// stored address whose ciphertext does not decrypt (<see cref="StoredConnectorConfiguration.Unreadable"/>).
    /// </summary>
    public const string AddressUnreadableCode = "connector_address_unreadable";

    /// <summary>
    /// The problem code of a save refused because an address holds more than its origin while secret
    /// encryption is not configured.
    /// </summary>
    public const string AddressNeedsEncryptionCode = "connector_address_needs_encryption";

    /// <summary>
    /// The 404 for a name no connector is registered under, matched in the spelling a configuration is
    /// stored under (<see cref="ConnectorNames.Canonical"/>), or null for a connector. Reading, turning
    /// off and deleting a configuration go by its stored row instead, so that one left by a connector
    /// this version no longer has can still be removed.
    /// </summary>
    private ObjectResult? RefuseUnknownConnector(string connectorName) =>
        ConnectorMetadataService.GetConfigurationTypeByConnectorId(connectorName) is null
            ? Problem(detail: $"'{LogText.Quote(connectorName)}' is not a connector", statusCode: StatusCodes.Status404NotFound, title: "Not Found")
            : null;

    private static bool IsGrantDrivenConnector(string connectorName) =>
        ConnectorNames.Canonical(connectorName) == ConnectorNames.Canonical(nameof(ConnectSource.GoogleHealth));

    private static bool SetsEnabled(JsonDocument configuration) =>
        configuration.RootElement.ValueKind == JsonValueKind.Object &&
        configuration.RootElement.EnumerateObject()
            .Any(property => ConnectorEnabledKey.Matches(property.Name));

    private ObjectResult RefuseGrantDrivenEnabled() =>
        this.BadRequestProblem("Google Health is enabled while it holds a Google sign-in. Disconnect it to stop syncing.");

    private ObjectResult RefuseGrantDrivenConfiguration() =>
        this.BadRequestProblem("Google Health options are saved at PUT /api/v4/google-health/options, which validates them.");

    private ObjectResult RefuseGrantDrivenGrant() =>
        this.BadRequestProblem("Google Health holds a Google sign-in. Connect and disconnect it at /api/v4/google-health.");

    /// <summary>
    /// Whether <paramref name="value"/> is what the connector already stores under
    /// <paramref name="field"/>. A number stored before its property became a choice saves back
    /// unchanged, so the rest of the document stays editable.
    /// </summary>
    private static bool IsStoredNumber(JsonDocument? stored, string field, double value) =>
        stored is { RootElement: { ValueKind: JsonValueKind.Object } root }
            && root.TryGetProperty(field, out var current)
            && current.ValueKind == JsonValueKind.Number
            && current.GetDouble() == value;

    /// <summary>
    /// Each of <paramref name="values"/> the connector sends in a request header
    /// (<see cref="ConnectorConfigurationBinder.HeaderKeyNames"/>) whose value is outside
    /// <see cref="ConnectorHeaderValue"/>, as a refused field.
    /// </summary>
    private static List<(string Field, string Message)> HeaderRefusals(
        string connectorName, IEnumerable<KeyValuePair<string, string>> values)
    {
        if (ConnectorMetadataService.GetConfigurationTypeByConnectorId(connectorName) is not { } configType)
            return [];

        var sent = ConnectorConfigurationBinder.HeaderKeyNames(configType);
        return values
            .Where(value => sent.Contains(value.Key) && !ConnectorHeaderValue.Carries(value.Value))
            .Select(value => (value.Key, ConnectorHeaderValue.SaveRefusal))
            .ToList();
    }

    private ActionResult ValidationRefusal(IEnumerable<(string Field, string Message)> errors) =>
        this.BadRequestValidationProblem(
            errors
                .GroupBy(error => error.Field)
                .ToDictionary(group => group.Key, group => group.Select(error => error.Message).ToArray()),
            "Configuration validation failed");

    /// <summary>
    /// Validates the configuration against the connector's schema, as each refused field and why.
    /// <paramref name="stored"/> yields the stored configuration that a number kept as stored and a required field
    /// left out are judged against, and is awaited only when one of them needs it.
    /// </summary>
    private async Task<List<(string Field, string Message)>> ValidateConfigurationAsync(
        string connectorName,
        JsonDocument configuration,
        Lazy<Task<JsonDocument?>> stored,
        CancellationToken ct)
    {
        var errors = new List<(string Field, string Message)>();

        var known = await _configService.GetBoundKeysAsync(connectorName, ct);
        if (known is not null && configuration.RootElement.ValueKind == JsonValueKind.Object)
        {
            errors.AddRange(configuration.RootElement.EnumerateObject()
                .Where(property => IsUnknownKey(property.Name, known))
                .Select(property => (LogText.Quote(property.Name), $"Unknown field '{LogText.Quote(property.Name)}'")));
            errors.AddRange(ConnectorConfigurationBinder.UnbindableKeys(known, configuration.RootElement)
                .Select(key => (key, UnbindableMessage(key, known[key], configuration.RootElement))));
            errors.AddRange(HeaderRefusals(connectorName, configuration.RootElement.EnumerateObject()
                .Where(property => property.Value.ValueKind == JsonValueKind.String)
                .Select(property => KeyValuePair.Create(property.Name, property.Value.GetString()!))));
        }

        var schema = await _configService.GetSchemaAsync(connectorName, ct);
        var schemaRoot = schema.RootElement;

        if (!schemaRoot.TryGetProperty("properties", out var schemaProperties))
        {
            return errors.Distinct().ToList();
        }

        var configRoot = configuration.RootElement;

        var secretFields = new HashSet<string>();
        if (schemaRoot.TryGetProperty("secrets", out var secretsArray))
        {
            foreach (var secret in secretsArray.EnumerateArray())
            {
                var name = secret.GetString();
                if (name != null) secretFields.Add(name);
            }
        }

        var required = ConnectorAddresses.RequiredIn(schemaRoot);

        var leftOut = required
            .Where(fieldName => !secretFields.Contains(fieldName) && !configRoot.TryGetProperty(fieldName, out _))
            .ToList();
        if (leftOut.Count > 0)
        {
            var effective = await _configService.GetEffectiveConfigurationAsync(connectorName, ct);
            var kept = await stored.Value;
            errors.AddRange(leftOut
                .Where(fieldName => !GivesValue(effective, fieldName) || HoldsValue(kept, fieldName))
                .Select(fieldName => (fieldName, $"Required field '{fieldName}' is missing")));
        }

        foreach (var configProp in configRoot.EnumerateObject())
        {
            if (!schemaProperties.TryGetProperty(configProp.Name, out var propSchema))
            {
                // Unknown property - could be a secret field or removed property
                continue;
            }

            if (propSchema.TryGetProperty("minimum", out var minProp) && configProp.Value.ValueKind == JsonValueKind.Number)
            {
                var minValue = minProp.GetDouble();
                var actualValue = configProp.Value.GetDouble();
                if (actualValue < minValue)
                {
                    errors.Add((configProp.Name, $"Field '{configProp.Name}' value {actualValue} is less than minimum {minValue}"));
                }
            }

            if (propSchema.TryGetProperty("maximum", out var maxProp) && configProp.Value.ValueKind == JsonValueKind.Number)
            {
                var maxValue = maxProp.GetDouble();
                var actualValue = configProp.Value.GetDouble();
                if (actualValue > maxValue)
                {
                    errors.Add((configProp.Name, $"Field '{configProp.Name}' value {actualValue} is greater than maximum {maxValue}"));
                }
            }

            if (propSchema.TryGetProperty("enum", out var enumProp) && configProp.Value.ValueKind == JsonValueKind.String)
            {
                var actualValue = configProp.Value.GetString();
                var validValues = enumProp.EnumerateArray()
                    .Where(v => v.ValueKind == JsonValueKind.String)
                    .Select(v => v.GetString())
                    .ToHashSet();
                if (validValues.Count > 0 && !validValues.Contains(actualValue))
                {
                    errors.Add((configProp.Name, $"Field '{configProp.Name}' value '{LogText.Quote(actualValue)}' is not one of: {string.Join(", ", validValues)}"));
                }
            }

            if (propSchema.TryGetProperty("enum", out var numbersProp) && configProp.Value.ValueKind == JsonValueKind.Number)
            {
                var actualValue = configProp.Value.GetDouble();
                var validValues = numbersProp.EnumerateArray()
                    .Where(v => v.ValueKind == JsonValueKind.Number)
                    .Select(v => v.GetDouble())
                    .ToList();
                if (validValues.Count > 0 && !validValues.Contains(actualValue)
                    && !IsStoredNumber(await stored.Value, configProp.Name, actualValue))
                {
                    errors.Add((configProp.Name, $"Field '{configProp.Name}' value {actualValue} is not one of: {string.Join(", ", validValues)}"));
                }
            }

            // The address the URL resolves to is not judged here; that is enforced at the sink,
            // where a row stored by any other path is covered too (see LinkLocalGuardHandler).
            if (propSchema.TryGetProperty("format", out var formatProp)
                && formatProp.GetString() == "uri"
                && configProp.Value.ValueKind == JsonValueKind.String)
            {
                var candidate = configProp.Value.GetString();
                var clearsOptional = string.IsNullOrWhiteSpace(candidate) && !required.Contains(configProp.Name);
                if (!clearsOptional && !IsAcceptableUri(candidate))
                {
                    errors.Add((
                        configProp.Name,
                        $"Field '{configProp.Name}' must be an http or https URL " +
                        "with no embedded credentials"));
                }
            }
        }

        return errors.Distinct().ToList();
    }

    /// <summary>
    /// Whether <paramref name="stored"/> holds a value of its own for <paramref name="fieldName"/>. A save that
    /// leaves it out would replace it with the server's: the connector would sign in to another account.
    /// </summary>
    private static bool HoldsValue(JsonDocument? stored, string fieldName) =>
        stored is { RootElement.ValueKind: JsonValueKind.Object }
        && stored.RootElement.TryGetProperty(fieldName, out var value)
        && value.ValueKind != JsonValueKind.Null
        && !(value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()));

    /// <summary>
    /// Whether <paramref name="effective"/>, a connector's effective configuration, holds a value for
    /// <paramref name="fieldName"/>, which a sync uses when none is stored.
    /// </summary>
    private static bool GivesValue(Dictionary<string, object?>? effective, string fieldName) =>
        effective?.GetValueOrDefault(fieldName) is { } value
        && !(value is string text && string.IsNullOrWhiteSpace(text));

    /// <summary>
    /// An <c>http</c>/<c>https</c> URL carrying no <c>user:password@</c> component. A value with no
    /// scheme of its own — a bare hostname, or a <c>host:port</c> pair — is accepted and treated as
    /// <c>https</c>.
    /// </summary>
    /// <remarks>
    /// The scheme-less allowance mirrors the connectors' own normalisation
    /// (<c>ConnectorUrl.ResolveBase</c> and <c>ConfigureConnectorClient</c> prepend
    /// <c>https://</c> to any stored value that is not already an absolute http/https URI), so
    /// validating here does not reject a value the connector would have accepted — an existing
    /// tenant re-saving <c>mysite.example</c> or <c>mysite.example:1337</c> must not start failing.
    /// <para>
    /// A scheme-less <c>host:port</c> cannot be told apart from an explicit scheme by an absolute
    /// parse alone: <c>Uri.TryCreate("mysite.example:1337", UriKind.Absolute, …)</c> succeeds with
    /// <c>Scheme == "mysite.example"</c> and an empty host, and <c>"localhost:1337"</c> the same way
    /// — 1337 is Nightscout's default self-hosted port, so that form is common. So once http/https
    /// has been accepted, what is left has to look like a host: no leading slash, and no colon
    /// except the one introducing a port. Both readings are
    /// <c>ConnectorUrl.TryResolveBase</c>, which the connectors resolve their base URL through.
    /// </para>
    /// <para>
    /// Embedded credentials are refused because a password belongs in the secret fields, which say
    /// that the connector holds a secret and so lock its destination
    /// (<see cref="DelegatedConfigurationGuard"/>). The check runs
    /// on the prepended form too, since <c>admin:hunter2@mysite.example</c> only reveals its
    /// userinfo once a scheme is in front of it.
    /// </para>
    /// </remarks>
    private static bool IsAcceptableUri(string? candidate)
    {
        return ConnectorUrl.TryResolveBase(candidate, out var resolved)
            && Uri.TryCreate(resolved, UriKind.Absolute, out var absolute)
            && string.IsNullOrEmpty(absolute.UserInfo);
    }

    /// <summary>
    /// Saves encrypted secrets for a connector.
    /// Secrets are encrypted using AES-256-GCM before storage. A secret the connector sends in a
    /// request header is saved without the whitespace around it, and refused when no header carries
    /// what remains (<see cref="ConnectorHeaderValue"/>).
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="secrets">Dictionary of secret property names to plaintext values</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Whether a live credential already held a saved Nightscout API secret, and when it stops.</returns>
    [HttpPut("{connectorName}/secrets")]
    [RemoteCommand(Invalidates = ["GetConfiguration", "GetAllConnectorStatus"])]
    [RequireScope(Scope.ConnectorsReadWrite)]
    [ProducesResponseType(typeof(ConnectorSecretsSaveResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SaveSecrets(
        string connectorName,
        [FromBody] Dictionary<string, string> secrets,
        CancellationToken ct)
    {
        if (IsGrantDrivenConnector(connectorName))
        {
            return RefuseGrantDrivenGrant();
        }

        if (RefuseUnknownConnector(connectorName) is { } unknown)
        {
            return unknown;
        }

        // Saving a Nightscout API secret adopts it as a working credential (see
        // RequireInteractiveSessionAttribute); other connector credentials hand out nothing.
        var adopts = ConnectorConfigurationService.AdoptedSecret(connectorName, secrets) is not null;
        if (adopts && await HttpContext.IsCallerInactiveAsync(ct))
        {
            return Challenge();
        }

        if (adopts && RequireInteractiveSessionAttribute.Refuses(HttpContext))
        {
            return RequireInteractiveSessionAttribute.IsHandedOff(HttpContext)
                ? RequireInteractiveSessionAttribute.SignInRequired(HttpContext)
                : Forbid();
        }

        if (ConnectorMetadataService.GetConfigurationTypeByConnectorId(connectorName) is { } configType)
            secrets = ConnectorConfigurationBinder.WithHeaderValuesTrimmed(configType, secrets);

        if (HeaderRefusals(connectorName, secrets) is [_, ..] refused)
        {
            _logger.LogWarning("Refused secrets for connector {ConnectorName}: {Errors}",
                LogText.Sanitize(connectorName), string.Join(", ", refused.Select(error => error.Message)));
            return ValidationRefusal(refused);
        }

        var modifiedBy = User.Identity?.Name ?? "api";
        _logger.LogInformation("Saving secrets for connector {ConnectorName} by {ModifiedBy}",
            LogText.Sanitize(connectorName), modifiedBy);

        var saver = adopts ? await SecretSaverAsync(ct) : null;
        return Ok(await _configService.SaveSecretsAsync(connectorName, secrets, modifiedBy, saver, ct));
    }

    /// <summary>
    /// The caller saving a Nightscout API secret, or null when no subject is authenticated. A caller whose
    /// presented credential lost its access before the save (<see cref="MemberAccessChangedException"/>)
    /// saves as one with no maker, who may not adopt: the secret is saved and no credential is made.
    /// </summary>
    private async Task<ConnectorSecretSaver?> SecretSaverAsync(CancellationToken ct)
    {
        var ceiling = HttpContext.CallerGrantCeiling() ?? GrantCeiling.Nothing;
        try
        {
            return await HttpContext.CredentialMakerAsync(ct) is { } maker
                ? new ConnectorSecretSaver(maker, ceiling.Scopes, ceiling.HistoryClamped)
                : null;
        }
        catch (MemberAccessChangedException)
        {
            return new ConnectorSecretSaver(null, ceiling.Scopes, ceiling.HistoryClamped);
        }
    }

    /// <summary>
    /// Verifies connector credentials against the provider without persisting anything.
    /// Accepts the combined configuration and secrets payload (the same field shapes the
    /// configuration and secrets PUT endpoints take) and attempts a live authentication.
    /// Connectors that do not support verification return <c>supported = false</c>.
    /// The submitted values are never stored, logged, or echoed back. A secret named in
    /// <c>storedSecrets</c> is read from the tenant's stored secrets and verified against the
    /// stored configuration, with the same outcome a submitted secret would give.
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="request">The configuration and secrets to verify</param>
    /// <param name="verifiers">The registered per-connector credential verifiers</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The verification outcome</returns>
    [HttpPost("{connectorName}/verify")]
    [RequireScope(Scope.ConnectorsReadWrite)]
    [EnableRateLimiting(ServiceRegistrationExtensions.ConnectorVerifyRateLimitPolicy)]
    [ProducesResponseType(typeof(ConnectorCredentialVerificationResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ConnectorCredentialVerificationResult>> VerifyCredentials(
        string connectorName,
        [FromBody] VerifyConnectorCredentialsRequest request,
        [FromServices] IEnumerable<IConnectorCredentialVerifier> verifiers,
        CancellationToken ct)
    {
        _logger.LogDebug("Verifying credentials for connector {ConnectorName}", LogText.Sanitize(connectorName));

        if (RefuseUnknownConnector(connectorName) is { } unknown)
        {
            return unknown;
        }

        var verifier = verifiers.FirstOrDefault(
            v => v.ConnectorId.Equals(connectorName, StringComparison.OrdinalIgnoreCase));
        if (verifier == null)
        {
            return Ok(ConnectorCredentialVerificationResult.NotSupported());
        }

        if (await RefuseSubmittedAsync(connectorName, request, ct) is { } refused)
        {
            return refused;
        }

        return Ok(await verifier.VerifyAsync(
            request.Configuration,
            request.Secrets ?? new Dictionary<string, string>(),
            request.StoredSecrets ?? [],
            ct));
    }

    /// <summary>
    /// The same schema gate the configuration PUT runs. The submitted values are bound to a live
    /// configuration that signs in, so a value waved through here is one the connector acts on without
    /// the bounds its schema declares.
    /// </summary>
    private async Task<ActionResult?> RefuseSubmittedAsync(
        string connectorName, VerifyConnectorCredentialsRequest request, CancellationToken ct)
    {
        if (request.Configuration is not { } submitted)
        {
            return null;
        }

        var stored = new Lazy<Task<JsonDocument?>>(
            async () => (await _configService.GetStoredAsync(connectorName, ct))?.Response.Configuration);
        var validationErrors = await ValidateConfigurationAsync(connectorName, submitted, stored, ct);
        return validationErrors.Count > 0 ? ValidationRefusal(validationErrors) : null;
    }

    /// <summary>
    /// Lists the people the connector's account follows, so that one can be chosen by name. Signs in
    /// with the submitted configuration and secrets, or with the stored ones that <c>storedSecrets</c>
    /// names, and stores nothing: neither the submitted values nor the names. When the submitted
    /// configuration signs in with other values than the stored one, a stored secret is not used and
    /// the answer is <c>signInNeeded</c>. A connector that lists nobody returns <c>supported = false</c>.
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="request">The configuration and secrets to sign in with</param>
    /// <param name="readers">The registered per-connector people readers</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The people, or why they could not be listed</returns>
    [HttpPost("{connectorName}/people")]
    [RemoteCommand]
    [RequireScope(Scope.ConnectorsReadWrite)]
    [EnableRateLimiting(ServiceRegistrationExtensions.ConnectorVerifyRateLimitPolicy)]
    [ProducesResponseType(typeof(ConnectorPeopleResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ConnectorPeopleResult>> GetPeople(
        string connectorName,
        [FromBody] VerifyConnectorCredentialsRequest request,
        [FromServices] IEnumerable<IConnectorPeopleReader> readers,
        CancellationToken ct)
    {
        if (RefuseUnknownConnector(connectorName) is { } unknown)
        {
            return unknown;
        }

        var reader = readers.FirstOrDefault(
            r => r.ConnectorId.Equals(connectorName, StringComparison.OrdinalIgnoreCase));
        if (reader == null)
        {
            return Ok(ConnectorPeopleResult.NotSupported());
        }

        if (await RefuseSubmittedAsync(connectorName, request, ct) is { } refused)
        {
            return refused;
        }

        return Ok(await reader.ReadAsync(
            request.Configuration,
            request.Secrets ?? new Dictionary<string, string>(),
            request.StoredSecrets ?? [],
            ct));
    }

    /// <summary>
    /// Gets status information for all registered connectors.
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <returns>List of connector status information</returns>
    [HttpGet]
    [RemoteQuery]
    [RequireScope(Scope.ConnectorsRead)]
    [ProducesResponseType(typeof(IReadOnlyList<ConnectorStatusInfo>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ConnectorStatusInfo>>> GetAllConnectorStatus(
        CancellationToken ct)
    {
        _logger.LogDebug("Getting all connector status");

        var status = await _configService.GetAllConnectorStatusAsync(ct);
        return Ok(status);
    }

    /// <summary>
    /// Enables or disables a connector. A stored configuration whose connector this version no longer
    /// has can be disabled, not enabled.
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="request">Request containing the active state</param>
    /// <param name="ct">Cancellation token</param>
    [HttpPatch("{connectorName}/active")]
    [RemoteCommand(Invalidates = ["GetConfiguration", "GetAllConnectorStatus"])]
    [RequireScope(Scope.ConnectorsReadWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetActive(
        string connectorName,
        [FromBody] SetActiveRequest request,
        CancellationToken ct)
    {
        if (IsGrantDrivenConnector(connectorName))
        {
            return RefuseGrantDrivenEnabled();
        }

        if (RefuseUnknownConnector(connectorName) is { } unknown
            && (request.IsActive || await _configService.GetStoredAsync(connectorName, ct) is null))
        {
            return unknown;
        }

        var modifiedBy = User.Identity?.Name ?? "api";
        _logger.LogInformation("Setting connector {ConnectorName} active={IsActive} by {ModifiedBy}",
            LogText.Sanitize(connectorName), request.IsActive, modifiedBy);

        await _configService.SetActiveAsync(connectorName, request.IsActive, modifiedBy, ct);
        return NoContent();
    }

    /// <summary>
    /// Says that the person a connector's account lists now is the one whose data the site wants, after the sync
    /// stopped because it is not the person whose data the site holds.
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="request">The person the connection list names</param>
    /// <param name="ct">Cancellation token</param>
    [HttpPost("{connectorName}/other-person")]
    [RemoteCommand(Invalidates = ["Services_GetConnections"])]
    [RequireScope(Scope.ConnectorsReadWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AcceptOtherPerson(
        string connectorName,
        [FromBody] AcceptOtherPersonRequest request,
        CancellationToken ct)
    {
        if (RefuseUnknownConnector(connectorName) is { } unknown)
        {
            return unknown;
        }

        return await _configService.AcceptOtherPersonAsync(connectorName, request.PersonId, ct)
            ? NoContent()
            : Problem(
                detail: "The account no longer lists this person, or the question was answered.",
                statusCode: StatusCodes.Status409Conflict,
                title: "Conflict");
    }

    /// <summary>
    /// Deletes all configuration and secrets for a connector.
    /// </summary>
    /// <param name="connectorName">The connector name</param>
    /// <param name="unreadRecords">What the connector could not read, which goes with its configuration.</param>
    /// <param name="ct">Cancellation token</param>
    [HttpDelete("{connectorName}")]
    [RemoteCommand(Invalidates = ["GetConfiguration", "GetAllConnectorStatus", "Services_GetConnectorCapabilities"])]
    [RequireScope(Scope.ConnectorsReadWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteConfiguration(
        string connectorName,
        [FromServices] IConnectorUnreadRecords unreadRecords,
        CancellationToken ct)
    {
        if (IsGrantDrivenConnector(connectorName))
        {
            return RefuseGrantDrivenGrant();
        }

        _logger.LogInformation("Deleting configuration for connector {ConnectorName}", LogText.Sanitize(connectorName));

        var deleted = await _configService.DeleteConfigurationAsync(connectorName, ct);
        // Also when it is gone already: no sync repairs what an attempt that failed here left in the bell.
        await unreadRecords.UpdateNotificationsAsync(connectorName, ct);
        if (!deleted)
        {
            return Problem(detail: $"No configuration found for connector '{LogText.Quote(connectorName)}'", statusCode: StatusCodes.Status404NotFound, title: "Not Found");
        }

        return NoContent();
    }
}

/// <summary>The answer to whose data a connector is to store.</summary>
/// <param name="PersonId">The id of <see cref="Nocturne.Core.Models.Services.Connection.OtherPerson"/>.</param>
public sealed record AcceptOtherPersonRequest([property: Required, StringLength(500)] string PersonId);
