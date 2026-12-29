using System.Globalization;
using dotAPNS;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Devices;

/// <summary>
/// Handles APNS (Apple Push Notification Service) integration for iOS Loop app notifications,
/// implementing <see cref="ILoopService"/> with 1:1 legacy JavaScript compatibility based on
/// <c>loop.js</c>. Manages the APNS client lifetime and exposes remote notification dispatch.
/// </summary>
/// <seealso cref="ILoopService"/>
/// <seealso cref="IApnsClientFactory"/>
public class LoopService : ILoopService, IDisposable
{
    private readonly TimeProvider _time;
    private readonly ILogger<LoopService> _logger;
    private readonly LoopConfiguration _configuration;
    private readonly IApnsClientFactory _apnsClientFactory;
    private readonly ITenantAccessor _tenant;
    private readonly IOnlySite _onlySite;
    private bool disposedValue;

    public LoopService(
        ILogger<LoopService> logger,
        IOptions<LoopConfiguration> configuration,
        IApnsClientFactory apnsClientFactory,
        ITenantAccessor tenant,
        IOnlySite onlySite,
        TimeProvider timeProvider
    )
    {
        _time = timeProvider;
        _logger = logger;
        _configuration = configuration.Value;
        _apnsClientFactory = apnsClientFactory;
        _tenant = tenant;
        _onlySite = onlySite;

        if (_apnsClientFactory.IsConfigured)
        {
            _logger.LogInformation(
                "Loop service initialized successfully with {Environment} APNS environment",
                _configuration.PushServerEnvironment
            );
        }
        else
        {
            _logger.LogWarning(
                "Loop service configuration is invalid, APNS client not available"
            );
        }
    }

    /// <summary>
    /// Sends a Loop notification via Apple Push Notification Service (APNS)
    /// Implements the legacy loop.sendNotification() functionality with 1:1 compatibility
    /// </summary>
    public async Task<LoopNotificationResponse> SendNotificationAsync(
        LoopNotificationData data,
        LoopProfileSettings? loopSettings,
        string remoteAddress,
        bool? isApnsProduction,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Processing Loop notification: {EventType} from {RemoteAddress}",
            data.EventType,
            remoteAddress
        );

        try
        {
            // Validate configuration (matches legacy validation)
            var configValidation = await ValidateConfigurationAsync(cancellationToken);
            if (!configValidation.IsValid)
            {
                return CreateErrorResponse(
                    configValidation.ErrorMessage ?? "Configuration validation failed"
                );
            }

            // Validate loop settings (matches legacy validation)
            var settingsValidation = ValidateLoopSettings(loopSettings);
            if (!settingsValidation.IsValid)
            {
                return CreateErrorResponse(
                    settingsValidation.ErrorMessage ?? "Settings validation failed"
                );
            }

            // Process notification based on event type (matches legacy logic)
            var notificationResult = await ProcessNotificationByEventType(
                data,
                loopSettings!, // Validation ensures this is not null
                remoteAddress,
                isApnsProduction,
                cancellationToken
            );

            return notificationResult;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unexpected error processing Loop notification from {RemoteAddress}: {EventType}",
                remoteAddress,
                data.EventType
            );

            return CreateErrorResponse($"Loop notification failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Validates Loop configuration settings
    /// Implements the legacy configuration validation checks
    /// </summary>
    public async Task<bool> IsConfigurationValidAsync(CancellationToken cancellationToken = default)
    {
        return _apnsClientFactory.IsConfigured && await TenantRefusalAsync(cancellationToken) is null;
    }

    /// <summary>
    /// Gets the current Loop configuration status for debugging
    /// </summary>
    public object GetConfigurationStatus()
    {
        return new
        {
            IsValid = _apnsClientFactory.IsConfigured,
            Message = _apnsClientFactory.IsConfigured ? "Configuration is valid" : "Configuration is invalid",
            HasApnsKey = !string.IsNullOrEmpty(_configuration.ApnsKey),
            HasApnsKeyId = !string.IsNullOrEmpty(_configuration.ApnsKeyId),
            HasDeveloperTeamId = !string.IsNullOrEmpty(_configuration.DeveloperTeamId)
                && _configuration.DeveloperTeamId.Length == 10,
            PushServerEnvironment = _configuration.PushServerEnvironment,
            ApnsClientFactoryConfigured = _apnsClientFactory.IsConfigured,
        };
    }

    /// <summary>
    /// Validates configuration settings matching legacy validation logic
    /// </summary>
    private async Task<(bool IsValid, string? ErrorMessage)> ValidateConfigurationAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_configuration.ApnsKey))
        {
            return (
                false,
                "Loop notification failed: Invalid configuration - set Loop:ApnsKey (or LOOP_APNS_KEY)."
            );
        }

        if (string.IsNullOrEmpty(_configuration.ApnsKeyId))
        {
            return (
                false,
                "Loop notification failed: Invalid configuration - set Loop:ApnsKeyId (or LOOP_APNS_KEY_ID)."
            );
        }

        if (
            string.IsNullOrEmpty(_configuration.DeveloperTeamId)
            || _configuration.DeveloperTeamId.Length != 10
        )
        {
            return (
                false,
                "Loop notification failed: Invalid configuration - set Loop:DeveloperTeamId (or LOOP_DEVELOPER_TEAM_ID)."
            );
        }

        return await TenantRefusalAsync(cancellationToken) is { } refusal
            ? (false, $"Loop notification failed: {refusal}")
            : (true, null);
    }

    /// <summary>Why this site may not push with the server's key (<see cref="LoopConfiguration.Tenants"/>), or null.</summary>
    private async Task<string?> TenantRefusalAsync(CancellationToken cancellationToken)
    {
        if (_configuration.Tenants.Length > 0)
            return _configuration.Tenants.Contains(_tenant.Context?.Slug, StringComparer.OrdinalIgnoreCase)
                ? null
                : "This site is not in Loop:Tenants.";

        return await _onlySite.IsAsync(cancellationToken)
            ? null
            : "This server has more than one site. Set Loop:Tenants to the sites that may send with its APNs key.";
    }

    /// <summary>
    /// Validates loop settings from user profile matching legacy validation logic
    /// </summary>
    private (bool IsValid, string? ErrorMessage) ValidateLoopSettings(LoopProfileSettings? loopSettings)
    {
        if (loopSettings == null)
        {
            return (false, "Loop notification failed: Could not find loopSettings in profile.");
        }

        if (string.IsNullOrEmpty(loopSettings.DeviceToken))
        {
            return (false, "Loop notification failed: Could not find deviceToken in loopSettings.");
        }

        if (string.IsNullOrEmpty(loopSettings.BundleIdentifier))
        {
            return (false, "Loop notification failed: Could not find bundleIdentifier in loopSettings.");
        }

        return (true, null);
    }

    /// <summary>
    /// Processes notification based on event type, implementing legacy event type handling
    /// </summary>
    private async Task<LoopNotificationResponse> ProcessNotificationByEventType(
        LoopNotificationData data,
        LoopProfileSettings loopSettings,
        string remoteAddress,
        bool? isApnsProduction,
        CancellationToken cancellationToken
    )
    {
        // Build payload and alert message based on event type (matches legacy logic exactly)
        var (payload, alert, isValid, errorMessage) = BuildNotificationPayload(data, remoteAddress);

        if (!isValid)
        {
            return CreateErrorResponse(errorMessage!);
        }

        // Create APNS client for this bundle ID using the factory
        var apnsClient = _apnsClientFactory.CreateClient(loopSettings.BundleIdentifier!);
        if (apnsClient == null)
        {
            return CreateErrorResponse("APNS client not initialized");
        }

        // Create APNS push notification using the correct dotAPNS API
        var push = new ApplePush(ApplePushType.Alert)
            .AddAlert(alert)
            .AddToken(loopSettings.DeviceToken!)
            .AddContentAvailable()
            .AddCustomProperty("interruption-level", "time-sensitive", addToApsDict: true);

        var production = isApnsProduction
            ?? !string.Equals(_configuration.PushServerEnvironment, "development", StringComparison.OrdinalIgnoreCase);
        if (!production)
        {
            push.SendToDevelopmentServer();
        }

        // Add custom payload properties to the root level
        foreach (var kvp in payload)
        {
            push.AddCustomProperty(kvp.Key, kvp.Value);
        }

        try
        {
            LoopNotificationResponse result;
            try
            {
                // Send notification via APNS
                var response = await apnsClient.SendAsync(push);

                if (response.IsSuccessful)
                {
                    _logger.LogInformation(
                        "Loop notification sent successfully: {EventType} from {RemoteAddress}",
                        data.EventType,
                        remoteAddress
                    );

                    result = new LoopNotificationResponse
                    {
                        Success = true,
                        Message = "Loop notification sent successfully",
                        Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(),
                        Data = new
                        {
                            eventType = data.EventType,
                            sentAt = payload["sent-at"],
                            expiration = payload["expiration"],
                        },
                    };
                }
                else
                {
                    var apnsErrorMessage =
                        $"APNs delivery failed: {response.ReasonString ?? "Unknown reason"}";
                    _logger.LogError(
                        "APNs delivery failed for {EventType}: {Reason}",
                        data.EventType,
                        response.ReasonString
                    );

                    result = CreateErrorResponse(apnsErrorMessage);
                }
            }
            finally
            {
                // Dispose the client if it implements IDisposable
                if (apnsClient is IDisposable disposableClient)
                {
                    disposableClient.Dispose();
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Exception during APNS delivery for {EventType}", data.EventType);
            return CreateErrorResponse($"APNs delivery failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Builds notification payload and alert message based on event type
    /// Implements the legacy payload building logic exactly
    /// </summary>
    private (
        Dictionary<string, object> payload,
        string alert,
        bool isValid,
        string? errorMessage
    ) BuildNotificationPayload(LoopNotificationData data, string remoteAddress)
    {
        var payload = new Dictionary<string, object>
        {
            ["remote-address"] = remoteAddress,
            ["notes"] = data.Notes ?? string.Empty,
            ["entered-by"] = data.EnteredBy ?? string.Empty,
        };

        string alert;

        // Process based on event type (matches legacy switch logic exactly)
        switch (data.EventType)
        {
            case TreatmentTypes.TemporaryOverrideCancel:
                payload["cancel-temporary-override"] = "true";
                alert = "Cancel Temporary Override";
                break;

            case TreatmentTypes.TemporaryOverride:
                payload["override-name"] = data.Reason ?? string.Empty;
                if (ParseLeadingInteger(data.Duration) is > 0 and var duration)
                {
                    payload["override-duration-minutes"] = duration;
                }
                alert = $"{data.ReasonDisplay ?? data.Reason} Temporary Override";
                break;

            case "Remote Carbs Entry":
                if (
                    !float.TryParse(
                        data.RemoteCarbs,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var carbsEntry
                    )
                    || carbsEntry <= 0
                )
                {
                    return (
                        new Dictionary<string, object>(),
                        string.Empty,
                        false,
                        $"Loop remote carbs failed. Incorrect carbs entry: {data.RemoteCarbs}"
                    );
                }

                payload["carbs-entry"] = carbsEntry;
                payload["absorption-time"] = 3.0; // Default 3 hours

                if (
                    !string.IsNullOrEmpty(data.RemoteAbsorption)
                    && float.TryParse(
                        data.RemoteAbsorption,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var absorption
                    )
                    && absorption > 0
                )
                {
                    payload["absorption-time"] = absorption;
                }

                if (!string.IsNullOrEmpty(data.Otp))
                {
                    payload["otp"] = data.Otp;
                }

                if (!string.IsNullOrEmpty(data.CreatedAt))
                {
                    payload["start-time"] = data.CreatedAt;
                }

                alert = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Remote Carbs Entry: {carbsEntry} grams\nAbsorption Time: {payload["absorption-time"]} hours"
                );
                break;

            case "Remote Bolus Entry":
                if (
                    !float.TryParse(
                        data.RemoteBolus,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var bolusEntry
                    )
                    || bolusEntry <= 0
                )
                {
                    return (
                        new Dictionary<string, object>(),
                        string.Empty,
                        false,
                        $"Loop remote bolus failed. Incorrect bolus entry: {data.RemoteBolus}"
                    );
                }

                payload["bolus-entry"] = bolusEntry;

                if (!string.IsNullOrEmpty(data.Otp))
                {
                    payload["otp"] = data.Otp;
                }

                alert = string.Create(CultureInfo.InvariantCulture, $"Remote Bolus Entry: {bolusEntry} U");
                break;

            default:
                return (
                    new Dictionary<string, object>(),
                    string.Empty,
                    false,
                    $"Loop notification failed: Unhandled event type: {data.EventType}"
                );
        }

        // Add notes and entered by to alert if present (matches legacy logic)
        if (!string.IsNullOrEmpty(data.Notes))
        {
            alert += $" - {data.Notes}";
        }

        if (!string.IsNullOrEmpty(data.EnteredBy))
        {
            alert += $" - {data.EnteredBy}";
        }

        // Add timestamps (matches legacy logic exactly)
        var now = _time.GetUtcNow();
        payload["sent-at"] = now.ToString("O", CultureInfo.InvariantCulture); // ISO 8601 format

        var expiration = now.AddMinutes(5); // Expire after 5 minutes
        payload["expiration"] = expiration.ToString("O", CultureInfo.InvariantCulture);

        return (payload, alert, true, null);
    }

    /// <summary>
    /// JavaScript <c>parseInt</c> semantics: NightscoutKit sends override durations as
    /// <c>"60.0"</c>, which <see cref="int.TryParse(string?, out int)"/> rejects.
    /// </summary>
    private static int? ParseLeadingInteger(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.TrimStart();
        var length = trimmed[0] is '-' or '+' ? 1 : 0;
        while (length < trimmed.Length && char.IsAsciiDigit(trimmed[length]))
            length++;

        return int.TryParse(
            trimmed[..length],
            NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out var parsed
        )
            ? parsed
            : null;
    }

    /// <summary>
    /// Creates a standardized error response
    /// </summary>
    private LoopNotificationResponse CreateErrorResponse(string message)
    {
        return new LoopNotificationResponse
        {
            Success = false,
            Message = message,
            Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(),
        };
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposedValue)
        {
            if (disposing)
            {
                // Factory manages its own resources
            }

            disposedValue = true;
        }
    }

    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
