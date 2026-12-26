using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// The codes Nocturne sends the sign-in error page (<c>/auth/error</c>) in its <c>error</c> parameter: the
/// authorization errors of RFC 6749 section 4.1.2.1, which a provider returns, and Nocturne's own, which a
/// provider's <c>error</c> never becomes. Setup's provider sign-in fails with the same codes, which its
/// callback only logs.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AuthErrorCode>))]
public enum AuthErrorCode
{
    [EnumMember(Value = "invalid_state"), JsonStringEnumMemberName("invalid_state")]
    InvalidState,

    /// <summary>The state was issued by this server, and the time to finish the sign-in ran out.</summary>
    [EnumMember(Value = "expired_state"), JsonStringEnumMemberName("expired_state")]
    ExpiredState,

    /// <summary>The state was issued for another flow: a sign-in, a link, a recovery link or setup.</summary>
    [EnumMember(Value = "invalid_intent"), JsonStringEnumMemberName("invalid_intent")]
    InvalidIntent,

    [EnumMember(Value = "identity_already_linked"), JsonStringEnumMemberName("identity_already_linked")]
    IdentityAlreadyLinked,

    [EnumMember(Value = "access_denied"), JsonStringEnumMemberName("access_denied")]
    AccessDenied,

    [EnumMember(Value = "invalid_request"), JsonStringEnumMemberName("invalid_request")]
    InvalidRequest,

    [EnumMember(Value = "unauthorized_client"), JsonStringEnumMemberName("unauthorized_client")]
    UnauthorizedClient,

    [EnumMember(Value = "unsupported_response_type"), JsonStringEnumMemberName("unsupported_response_type")]
    UnsupportedResponseType,

    [EnumMember(Value = "invalid_scope"), JsonStringEnumMemberName("invalid_scope")]
    InvalidScope,

    [EnumMember(Value = "server_error"), JsonStringEnumMemberName("server_error")]
    ServerError,

    [EnumMember(Value = "temporarily_unavailable"), JsonStringEnumMemberName("temporarily_unavailable")]
    TemporarilyUnavailable,

    [EnumMember(Value = "callback_failed"), JsonStringEnumMemberName("callback_failed")]
    CallbackFailed,

    [EnumMember(Value = "provider_error"), JsonStringEnumMemberName("provider_error")]
    ProviderError,

    /// <summary>The provider was removed, turned off or, for Nocturne Relay, stopped being offered after the sign-in started, or cannot be used for this flow.</summary>
    [EnumMember(Value = "invalid_provider"), JsonStringEnumMemberName("invalid_provider")]
    InvalidProvider,

    /// <summary>The callback of a Nocturne Relay sign-in names another issuer, or none (RFC 9207).</summary>
    [EnumMember(Value = "invalid_issuer"), JsonStringEnumMemberName("invalid_issuer")]
    InvalidIssuer,

    [EnumMember(Value = "token_exchange_failed"), JsonStringEnumMemberName("token_exchange_failed")]
    TokenExchangeFailed,

    /// <summary>The provider's proof of who signed in, an ID token or a user profile, could not be read or trusted.</summary>
    [EnumMember(Value = "invalid_id_token"), JsonStringEnumMemberName("invalid_id_token")]
    InvalidIdToken,

    /// <summary>The ID token was not issued for this sign-in.</summary>
    [EnumMember(Value = "invalid_nonce"), JsonStringEnumMemberName("invalid_nonce")]
    InvalidNonce,

    /// <summary>The account setup created for the first owner is gone.</summary>
    [EnumMember(Value = "subject_not_found"), JsonStringEnumMemberName("subject_not_found")]
    SubjectNotFound,

    /// <summary>A link ended without the provider account added, for no reason that has a code.</summary>
    [EnumMember(Value = "link_failed"), JsonStringEnumMemberName("link_failed")]
    LinkFailed,

    /// <summary>A recovery link came back after its recovery session had ended.</summary>
    [EnumMember(Value = "recovery_session_required"), JsonStringEnumMemberName("recovery_session_required")]
    RecoverySessionRequired,

    /// <summary>The person stopped a sign-in through Nocturne Relay on its consent page.</summary>
    [EnumMember(Value = "relay_consent_declined"), JsonStringEnumMemberName("relay_consent_declined")]
    RelayConsentDeclined,

    /// <summary>
    /// The relay plan is in its grace period, which admits only people who signed in through the relay
    /// before, and the person has not.
    /// </summary>
    [EnumMember(Value = "relay_not_linked"), JsonStringEnumMemberName("relay_not_linked")]
    RelayNotLinked,

    [EnumMember(Value = "relay_plan_ended"), JsonStringEnumMemberName("relay_plan_ended")]
    RelayPlanEnded,

    /// <summary>Nocturne Relay, or the account provider behind it, cannot sign anyone in now.</summary>
    [EnumMember(Value = "relay_unavailable"), JsonStringEnumMemberName("relay_unavailable")]
    RelayUnavailable,

    /// <summary>The account provider behind Nocturne Relay refused the person.</summary>
    [EnumMember(Value = "relay_denied"), JsonStringEnumMemberName("relay_denied")]
    RelayDenied,

    /// <summary>An owner tried to link Nocturne Relay sign-in without a passkey (protocol 1.5 section 7).</summary>
    [EnumMember(Value = "relay_passkey_required"), JsonStringEnumMemberName("relay_passkey_required")]
    RelayPasskeyRequired,

    [EnumMember(Value = "relay_error"), JsonStringEnumMemberName("relay_error")]
    RelayError,
}

public static class AuthErrorCodeExtensions
{
    public static string ToWireString(this AuthErrorCode code) => EnumWireNames<AuthErrorCode>.Of(code);
}
