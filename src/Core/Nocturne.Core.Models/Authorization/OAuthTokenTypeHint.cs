using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Authorization;

/// <summary>The <c>token_type_hint</c> values a client may send when it revokes or introspects a token (RFC 7009 section 2.1).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<OAuthTokenTypeHint>))]
public enum OAuthTokenTypeHint
{
    [EnumMember(Value = "access_token"), JsonStringEnumMemberName("access_token")]
    AccessToken,

    [EnumMember(Value = "refresh_token"), JsonStringEnumMemberName("refresh_token")]
    RefreshToken,
}
