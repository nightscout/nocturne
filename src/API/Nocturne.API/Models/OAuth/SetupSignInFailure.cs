using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Models.OAuth;

/// <summary>
/// Why setup's provider sign-in ended without a session, for the setup page's <c>reason</c>
/// parameter. A subject that was proved and then refused is named by its <see cref="SignInRefusal"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SetupSignInFailure>))]
public enum SetupSignInFailure
{
    [EnumMember(Value = "setup_already_complete"), JsonStringEnumMemberName("setup_already_complete")]
    SetupAlreadyComplete,

    /// <summary>Anything else. The provider's own code is only logged, since anyone can put one in the address.</summary>
    [EnumMember(Value = "sign_in_failed"), JsonStringEnumMemberName("sign_in_failed")]
    SignInFailed,
}

public static class SetupSignInFailureExtensions
{
    public static string ToWireString(this SetupSignInFailure failure) => EnumWireNames<SetupSignInFailure>.Of(failure);
}
