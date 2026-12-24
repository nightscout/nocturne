using Nocturne.API.Models.OAuth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// The errors Nocturne Relay's sign-in broker returns a person with (protocol 1.5 section 5), as the
/// <see cref="AuthErrorCode"/> the error page names to them.
/// </summary>
/// <remarks>
/// The relay sends an OAuth error code in <c>error</c> and its own reason, a code too, in
/// <c>error_description</c> (<c>access_denied</c> with <c>consent_declined</c>, <c>not_linked</c>,
/// <c>plan_ended</c> or <c>upstream_denied</c>; <c>temporarily_unavailable</c> with
/// <c>idp_unavailable</c> or <c>rate_limited</c>), so the reason decides and the error is the fallback.
/// </remarks>
public static class RelaySignInErrors
{
    public static AuthErrorCode ToAuthError(string? error, string? reason) => reason switch
    {
        "consent_declined" => AuthErrorCode.RelayConsentDeclined,
        "not_linked" => AuthErrorCode.RelayNotLinked,
        "plan_ended" => AuthErrorCode.RelayPlanEnded,
        "idp_unavailable" or "rate_limited" => AuthErrorCode.RelayUnavailable,
        "upstream_denied" => AuthErrorCode.RelayDenied,
        _ => EnumWireNames<OAuthErrorCode>.Parse(error) switch
        {
            OAuthErrorCode.TemporarilyUnavailable or OAuthErrorCode.ServerError => AuthErrorCode.RelayUnavailable,
            OAuthErrorCode.AccessDenied => AuthErrorCode.RelayDenied,
            _ => AuthErrorCode.RelayError,
        },
    };

    /// <summary>The description sent with the code; the relay's own description is a code, not text for a person.</summary>
    public static string Describe(AuthErrorCode code) => code switch
    {
        AuthErrorCode.RelayConsentDeclined => "The sign-in through Nocturne Relay was stopped on the consent page.",
        AuthErrorCode.RelayNotLinked => "The Nocturne Relay plan of this server is in its grace period, which admits no new sign-ins.",
        AuthErrorCode.RelayPlanEnded => "The Nocturne Relay plan of this server has ended.",
        AuthErrorCode.RelayUnavailable => "Nocturne Relay cannot sign you in now.",
        AuthErrorCode.RelayDenied => "The account provider refused the sign-in.",
        _ => "Nocturne Relay refused the sign-in.",
    };

    /// <summary>The wire string of <paramref name="code"/>, for the error page's <c>error</c> parameter.</summary>
    public static string Wire(AuthErrorCode code) => EnumWireNames<AuthErrorCode>.Of(code);
}
