using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Connectors;

/// <summary>
/// Why a connector did not sync, or a sync failed. The web app turns each value into its own text, so
/// no sync result or connector health carries English that a person reads.
/// </summary>
/// <remarks>
/// A member that starts with <c>GoogleHealth</c> is a Google Health import code, named for its snake
/// case code (<c>rate_limited</c> is <c>GoogleHealthRateLimited</c>).
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<ConnectorSyncReason>))]
public enum ConnectorSyncReason
{
    /// <summary>A sync failed and nothing names the cause.</summary>
    Failed,

    /// <summary>The person turned the connector off.</summary>
    TurnedOff,

    /// <summary>The connector has no stored settings, or lacks a required one.</summary>
    NotSetUp,

    /// <summary>The stored settings failed to load.</summary>
    UnreadableSettings,

    /// <summary>A stored address does not decrypt under the instance key.</summary>
    UnreadableAddress,

    /// <summary>A setting holds a character that cannot go in a request header.</summary>
    SettingsNotSendable,

    /// <summary>The vendor refused the sign-in.</summary>
    SignInFailed,

    /// <summary>A fetch from the vendor failed.</summary>
    FetchFailed,

    /// <summary>Storing the fetched records failed.</summary>
    PublishFailed,

    /// <summary>The outbound guard refused a request, so it was never sent.</summary>
    RequestRefused,

    /// <summary>The sync ran longer than its limit.</summary>
    TimedOut,

    /// <summary>The sync finished but the connector stored no new reading for too long.</summary>
    Stalled,

    /// <summary>Another sync of the connector is running.</summary>
    AlreadyRunning,

    /// <summary>The connector is not installed or is switched off for the instance.</summary>
    ConnectorUnavailable,

    /// <summary>The requested date range is not valid.</summary>
    InvalidRange,

    GoogleHealthNotConnected,
    GoogleHealthNoClient,
    GoogleHealthClientChanged,
    GoogleHealthInvalidCallback,
    GoogleHealthInvalidClientCredentials,
    GoogleHealthOauthScopeConfiguration,
    GoogleHealthOauthRequestInvalid,
    GoogleHealthInvalidTokenResponse,
    GoogleHealthAccountMismatch,
    GoogleHealthExpiredSignin,
    GoogleHealthOfflineAccessRequired,
    GoogleHealthPartialConsent,
    GoogleHealthPermissionDenied,
    GoogleHealthReconnectRequired,
    GoogleHealthRateLimited,
    GoogleHealthGoogleUnavailable,
    GoogleHealthAccountNotLinked,
    GoogleHealthInvalidGoogleRequest,
    GoogleHealthPreviewAccessDenied,
    GoogleHealthGoogleResourceNotFound,
    GoogleHealthDataAccessDenied,
    GoogleHealthInvalidTimeRange,
    GoogleHealthInvalidFilterOperator,
    GoogleHealthInvalidGoogleFilter,
    GoogleHealthInvalidGoogleDataType,
    GoogleHealthInvalidSourceFamily,
    GoogleHealthInvalidGoogleResponse,
    GoogleHealthUnsupportedType,
    GoogleHealthRevokeInGoogle,
    GoogleHealthHistoryTooLarge,
    GoogleHealthInvalidGoogleData,
    GoogleHealthPaginationFailed,
    GoogleHealthInternalSync,
    GoogleHealthInternalSyncNativeWrite,
    GoogleHealthActivationFailed,
}
