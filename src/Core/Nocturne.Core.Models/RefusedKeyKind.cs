using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>What a key that a site refused is to that site.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RefusedKeyKind>))]
public enum RefusedKeyKind
{
    /// <summary>No key of the site, in any state, matches what was sent.</summary>
    [EnumMember(Value = "unknown_key"), JsonStringEnumMemberName("unknown_key")]
    UnknownKey,

    /// <summary>A key that was revoked, or whose holder has no access to the site any more.</summary>
    [EnumMember(Value = "revoked_key"), JsonStringEnumMemberName("revoked_key")]
    RevokedKey,

    [EnumMember(Value = "expired_key"), JsonStringEnumMemberName("expired_key")]
    ExpiredKey,

    [EnumMember(Value = "revoked_app_connection"), JsonStringEnumMemberName("revoked_app_connection")]
    RevokedAppConnection,

    [EnumMember(Value = "expired_app_connection"), JsonStringEnumMemberName("expired_app_connection")]
    ExpiredAppConnection,
}
