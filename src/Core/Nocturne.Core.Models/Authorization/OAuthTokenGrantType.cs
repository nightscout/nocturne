using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// The <c>grant_type</c> values the token endpoint takes. <see cref="OAuthGrantTypes"/> is something
/// else: the kinds of grant Nocturne stores.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<OAuthTokenGrantType>))]
public enum OAuthTokenGrantType
{
    [EnumMember(Value = "authorization_code"), JsonStringEnumMemberName("authorization_code")]
    AuthorizationCode,

    [EnumMember(Value = "refresh_token"), JsonStringEnumMemberName("refresh_token")]
    RefreshToken,

    [EnumMember(Value = "urn:ietf:params:oauth:grant-type:device_code"), JsonStringEnumMemberName("urn:ietf:params:oauth:grant-type:device_code")]
    DeviceCode,
}
