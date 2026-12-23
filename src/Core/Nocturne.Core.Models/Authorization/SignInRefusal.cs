using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// Why a proved subject was not signed in. The wire name is the reason in audit rows, in the login and
/// setup pages' <c>reason</c> parameter, and in the refusal of an authenticator code.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SignInRefusal>))]
public enum SignInRefusal
{
    [EnumMember(Value = "not_a_member"), JsonStringEnumMemberName("not_a_member")]
    NotAMember,

    /// <summary>The subject's account is on another server, which is where it signs in.</summary>
    [EnumMember(Value = "remote_account"), JsonStringEnumMemberName("remote_account")]
    RemoteAccount,

    /// <summary>No subject row has the id the method proved.</summary>
    [EnumMember(Value = "subject_not_found"), JsonStringEnumMemberName("subject_not_found")]
    SubjectNotFound,

    /// <summary>A factor the subject was proved with was removed before the session was stored.</summary>
    [EnumMember(Value = "factor_removed"), JsonStringEnumMemberName("factor_removed")]
    FactorRemoved,
}

public static class SignInRefusalExtensions
{
    public static string ToWireString(this SignInRefusal reason) => EnumWireNames<SignInRefusal>.Of(reason);
}
