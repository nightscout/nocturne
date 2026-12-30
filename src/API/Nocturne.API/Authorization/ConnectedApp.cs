using System.Diagnostics.CodeAnalysis;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// Tells an app a person connected on the consent page, calling with its OAuth access token, from every other
/// credential: a session, an API secret, a direct token, a share or guest link and the instance key.
/// </summary>
internal static class ConnectedApp
{
    /// <summary>The <see cref="Extensions.ProblemCodeExtensions.CodeExtension"/> of the refusal of any other credential.</summary>
    public const string RequiredCode = "oauth_app_required";

    /// <summary>
    /// Whether the caller is one. The JWT that Nightscout's authorization request exchanges a direct token for is an
    /// OAuth access token too, and names no client.
    /// </summary>
    public static bool Is(
        [NotNullWhen(true)] AuthContext? auth, out Guid subjectId, [NotNullWhen(true)] out string? clientId)
    {
        if (auth is { IsAuthenticated: true, AuthType: AuthType.OAuthAccessToken, SubjectId: { } subject, ClientId: { Length: > 0 } client })
        {
            (subjectId, clientId) = (subject, client);
            return true;
        }

        (subjectId, clientId) = (default, null);
        return false;
    }
}
