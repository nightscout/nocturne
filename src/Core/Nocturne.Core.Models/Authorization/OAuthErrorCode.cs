using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// The <c>error</c> codes of the OAuth endpoints (RFC 6749 sections 4.1.2.1 and 5.2, RFC 7591 section
/// 3.2.2 and RFC 8628 section 3.5). A client reads a code it does not know as a string: a server newer
/// than the client may answer with one.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<OAuthErrorCode>))]
public enum OAuthErrorCode
{
    [EnumMember(Value = "invalid_request"), JsonStringEnumMemberName("invalid_request")]
    InvalidRequest,

    [EnumMember(Value = "invalid_client"), JsonStringEnumMemberName("invalid_client")]
    InvalidClient,

    [EnumMember(Value = "invalid_grant"), JsonStringEnumMemberName("invalid_grant")]
    InvalidGrant,

    [EnumMember(Value = "unauthorized_client"), JsonStringEnumMemberName("unauthorized_client")]
    UnauthorizedClient,

    [EnumMember(Value = "unsupported_grant_type"), JsonStringEnumMemberName("unsupported_grant_type")]
    UnsupportedGrantType,

    [EnumMember(Value = "unsupported_response_type"), JsonStringEnumMemberName("unsupported_response_type")]
    UnsupportedResponseType,

    [EnumMember(Value = "invalid_scope"), JsonStringEnumMemberName("invalid_scope")]
    InvalidScope,

    [EnumMember(Value = "access_denied"), JsonStringEnumMemberName("access_denied")]
    AccessDenied,

    [EnumMember(Value = "server_error"), JsonStringEnumMemberName("server_error")]
    ServerError,

    [EnumMember(Value = "temporarily_unavailable"), JsonStringEnumMemberName("temporarily_unavailable")]
    TemporarilyUnavailable,

    [EnumMember(Value = "authorization_pending"), JsonStringEnumMemberName("authorization_pending")]
    AuthorizationPending,

    [EnumMember(Value = "slow_down"), JsonStringEnumMemberName("slow_down")]
    SlowDown,

    [EnumMember(Value = "expired_token"), JsonStringEnumMemberName("expired_token")]
    ExpiredToken,

    [EnumMember(Value = "invalid_redirect_uri"), JsonStringEnumMemberName("invalid_redirect_uri")]
    InvalidRedirectUri,

    [EnumMember(Value = "invalid_client_metadata"), JsonStringEnumMemberName("invalid_client_metadata")]
    InvalidClientMetadata,

    /// <summary>No RFC names it: the grant a person asked to change or revoke is not theirs or does not exist.</summary>
    [EnumMember(Value = "not_found"), JsonStringEnumMemberName("not_found")]
    NotFound,
}
