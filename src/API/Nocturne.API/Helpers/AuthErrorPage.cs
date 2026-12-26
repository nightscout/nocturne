using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Helpers;

/// <summary>
/// The address of the web app's sign-in error page. It carries a code and no text: the page words every
/// message itself, so a link cannot put a provider's description or an exception's text on it.
/// </summary>
public static class AuthErrorPage
{
    /// <param name="error">The code the page maps to its message.</param>
    /// <param name="fromRecovery">
    /// The failure came from linking a provider under a recovery session. A refused link leaves
    /// that session usable, so the page offers the way back to it; a refusal carries the same
    /// codes as an ordinary sign-in, so the code alone cannot tell the page.
    /// </param>
    public static string Url(AuthErrorCode error, bool fromRecovery = false) =>
        $"/auth/error?error={error.ToWireString()}" + (fromRecovery ? "&flow=recovery" : "");
}
