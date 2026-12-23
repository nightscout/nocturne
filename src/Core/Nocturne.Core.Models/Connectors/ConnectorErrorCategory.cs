using System.Text.RegularExpressions;

namespace Nocturne.Core.Models.Connectors;

/// <summary>
/// The kind of a connector's current error, coarse enough to report outside the tenant. The stored
/// message is free text from a vendor, an exception or a connector, and can name the account or the
/// address it failed on, so only the category it maps to leaves the instance.
/// </summary>
/// <remarks>
/// A stored <see cref="ConnectorSyncReason"/> decides the category alone, except the two that name no
/// cause, <see cref="ConnectorSyncReason.Failed"/> and <see cref="ConnectorSyncReason.FetchFailed"/>:
/// those read the message like a row with no reason does. The exception is deliberate and temporary.
/// The writers store one of the two for almost every failure, so text is the only source of the cause
/// until they store specific reasons (#5808). A message is read for HTTP status codes, exception names
/// and the phrases the connector base writes (<c>AuthTokenProviderBase</c>,
/// <c>ConnectorBackgroundService</c>). Rules are tried in order and the first match wins, so a status
/// code decides before a word that several kinds share. A message nothing matches is
/// <see cref="Unknown"/>.
/// </remarks>
public static partial class ConnectorErrorCategory
{
    public const string None = "none";
    public const string Auth = "auth";
    public const string RateLimited = "rate_limited";
    public const string Network = "network";
    public const string Upstream = "upstream";
    public const string Config = "config";
    public const string Unknown = "unknown";

    private static readonly (string Category, Regex Pattern)[] Rules =
    [
        (RateLimited, RateLimitedPattern()),
        (Auth, AuthStatusPattern()),
        (Upstream, UpstreamStatusPattern()),
        (Auth, AuthPhrasePattern()),
        (Config, ConfigPattern()),
        (Network, NetworkPattern()),
        (Upstream, UpstreamPhrasePattern()),
    ];

    /// <summary>
    /// The category of a connector's current error. A stored reason decides, except
    /// <see cref="ConnectorSyncReason.Failed"/> and <see cref="ConnectorSyncReason.FetchFailed"/>, which
    /// name no cause and read the message until the writers store specific reasons (#5808); with no
    /// message, or one no rule matches, they give <see cref="OfReason"/>. A healthy connector with no reason and no message has
    /// none; an unhealthy one with neither is <see cref="Unknown"/>.
    /// </summary>
    public static string Classify(bool isHealthy, ConnectorSyncReason? lastErrorReason, string? lastErrorMessage)
    {
        var text = string.IsNullOrWhiteSpace(lastErrorMessage) ? null : lastErrorMessage;
        if (lastErrorReason is { } reason && !(text is not null && NamesNoCause(reason)))
            return OfReason(reason);

        if (text is null)
            return isHealthy ? None : Unknown;

        foreach (var (category, pattern) in Rules)
        {
            if (pattern.IsMatch(text))
                return category;
        }

        return lastErrorReason is { } catchAll ? OfReason(catchAll) : Unknown;
    }

    private static bool NamesNoCause(ConnectorSyncReason reason) =>
        reason is ConnectorSyncReason.Failed or ConnectorSyncReason.FetchFailed;

    /// <summary>
    /// Every member is mapped by name, so a member added to <see cref="ConnectorSyncReason"/> throws here
    /// until it is given a category, and the test over every member fails first.
    /// </summary>
    internal static string OfReason(ConnectorSyncReason reason) =>
        reason switch
        {
            ConnectorSyncReason.Failed => Unknown,
            ConnectorSyncReason.TurnedOff => Config,
            ConnectorSyncReason.NotSetUp => Config,
            ConnectorSyncReason.UnreadableSettings => Config,
            ConnectorSyncReason.UnreadableAddress => Config,
            ConnectorSyncReason.SettingsNotSendable => Config,
            ConnectorSyncReason.SignInFailed => Auth,
            ConnectorSyncReason.SignInCredentialsRefused => Auth,
            ConnectorSyncReason.SignInSecretRefused => Auth,
            ConnectorSyncReason.SignInAccountLocked => Auth,
            ConnectorSyncReason.SignInReconnectRequired => Auth,
            ConnectorSyncReason.SignInAccountActionRequired => Auth,
            ConnectorSyncReason.SignInWrongServer => Auth,
            ConnectorSyncReason.SignInBlocked => Config,
            ConnectorSyncReason.SignInWrongAddress => Config,
            ConnectorSyncReason.SignInSavedAccountUnusable => Config,
            ConnectorSyncReason.SignInUnavailable => Upstream,
            ConnectorSyncReason.FetchFailed => Upstream,
            ConnectorSyncReason.PublishFailed => Unknown,
            ConnectorSyncReason.RequestRefused => Config,
            ConnectorSyncReason.TimedOut => Network,
            ConnectorSyncReason.Stalled => Config,
            ConnectorSyncReason.AlreadyRunning => Unknown,
            ConnectorSyncReason.ConnectorUnavailable => Config,
            ConnectorSyncReason.InvalidRange => Config,
            ConnectorSyncReason.ReimportCutShort => Upstream,
            ConnectorSyncReason.GlookoInsulinHeld => Upstream,
            ConnectorSyncReason.GlookoTimeZonesUnreadable => Config,
            ConnectorSyncReason.GlookoTimeZoneUnknown => Config,
            ConnectorSyncReason.GlookoGlucoseUnitUnknown => Upstream,
            ConnectorSyncReason.EversenseFollowsNobody => Config,
            ConnectorSyncReason.EversenseFollowsSeveral => Config,
            ConnectorSyncReason.TwiistFollowsNobody => Config,
            ConnectorSyncReason.TwiistFollowsSeveral => Config,
            ConnectorSyncReason.GoogleHealthNotConnected => Auth,
            ConnectorSyncReason.GoogleHealthNoClient => Config,
            ConnectorSyncReason.GoogleHealthClientChanged => Auth,
            ConnectorSyncReason.GoogleHealthInvalidCallback => Auth,
            ConnectorSyncReason.GoogleHealthInvalidClientCredentials => Auth,
            ConnectorSyncReason.GoogleHealthOauthScopeConfiguration => Config,
            ConnectorSyncReason.GoogleHealthOauthRequestInvalid => Config,
            ConnectorSyncReason.GoogleHealthInvalidTokenResponse => Upstream,
            ConnectorSyncReason.GoogleHealthAccountMismatch => Auth,
            ConnectorSyncReason.GoogleHealthExpiredSignin => Auth,
            ConnectorSyncReason.GoogleHealthOfflineAccessRequired => Auth,
            ConnectorSyncReason.GoogleHealthPartialConsent => Auth,
            ConnectorSyncReason.GoogleHealthPermissionDenied => Auth,
            ConnectorSyncReason.GoogleHealthReconnectRequired => Auth,
            ConnectorSyncReason.GoogleHealthRateLimited => RateLimited,
            ConnectorSyncReason.GoogleHealthGoogleUnavailable => Upstream,
            ConnectorSyncReason.GoogleHealthAccountNotLinked => Auth,
            ConnectorSyncReason.GoogleHealthInvalidGoogleRequest => Upstream,
            ConnectorSyncReason.GoogleHealthPreviewAccessDenied => Auth,
            ConnectorSyncReason.GoogleHealthGoogleResourceNotFound => Upstream,
            ConnectorSyncReason.GoogleHealthDataAccessDenied => Auth,
            ConnectorSyncReason.GoogleHealthInvalidTimeRange => Upstream,
            ConnectorSyncReason.GoogleHealthInvalidFilterOperator => Upstream,
            ConnectorSyncReason.GoogleHealthInvalidGoogleFilter => Upstream,
            ConnectorSyncReason.GoogleHealthInvalidGoogleDataType => Upstream,
            ConnectorSyncReason.GoogleHealthInvalidSourceFamily => Upstream,
            ConnectorSyncReason.GoogleHealthInvalidGoogleResponse => Upstream,
            ConnectorSyncReason.GoogleHealthUnsupportedType => Upstream,
            ConnectorSyncReason.GoogleHealthRevokeInGoogle => Auth,
            ConnectorSyncReason.GoogleHealthHistoryTooLarge => Upstream,
            ConnectorSyncReason.GoogleHealthInvalidGoogleData => Upstream,
            ConnectorSyncReason.GoogleHealthPaginationFailed => Upstream,
            ConnectorSyncReason.GoogleHealthInternalSync => Unknown,
            ConnectorSyncReason.GoogleHealthInternalSyncNativeWrite => Unknown,
            ConnectorSyncReason.GoogleHealthActivationFailed => Unknown,
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
        };

    [GeneratedRegex(@"\b429\b|too many requests|rate[ -]?limit|throttl", RegexOptions.IgnoreCase)]
    private static partial Regex RateLimitedPattern();

    [GeneratedRegex(@"(status|code|http)\D{0,40}\b40[13]\b|\b40[13]\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex AuthStatusPattern();

    [GeneratedRegex(@"(status|code|http)\D{0,40}\b5\d\d\b|\b5\d\d\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex UpstreamStatusPattern();

    [GeneratedRegex(
        @"unauthori[sz]ed|forbidden|did not accept this sign-in|SignIn(CredentialsRefused|SecretRefused|AccountLocked|ReconnectRequired|AccountActionRequired|WrongServer)\b|authenticat|credential|password|invalid_grant|access denied|denied data access|rejected the session|session expired|(access|refresh) token",
        RegexOptions.IgnoreCase)]
    private static partial Regex AuthPhrasePattern();

    [GeneratedRegex(
        @"not configured|configuration|Sign-in failed: RequestRefused\b|saved account ID cannot be sent|must be an http|must stay under|invalid ur[il]|UriFormatException|is required|missing required",
        RegexOptions.IgnoreCase)]
    private static partial Regex ConfigPattern();

    [GeneratedRegex(
        @"SocketException|HttpIOException|no such host|name resolution|name or service not known|connection (refused|reset|closed)|actively refused|timed out|timeout|TaskCanceledException|sync exceeded|\bSSL\b|certificate|network|unreachable",
        RegexOptions.IgnoreCase)]
    private static partial Regex NetworkPattern();

    [GeneratedRegex(
        @"internal server error|bad gateway|service unavailable|could not sign in|SignInUnavailable\b|no data returned|newer data format|JsonException|invalid start of a value|unexpected response",
        RegexOptions.IgnoreCase)]
    private static partial Regex UpstreamPhrasePattern();
}
