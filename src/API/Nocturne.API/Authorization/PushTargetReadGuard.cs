using Nocturne.API.Extensions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Authorization;

/// <summary>
/// Leaves the fields that name the phone remote commands go to out of a profile answer, for a caller that is
/// neither the uploader nor the site's own.
/// </summary>
/// <remarks>
/// A caller that writes profiles reads them, so a profile it reads and saves back keeps them. LoopFollow and Loop
/// Caregiver read them with a token that only reads, so a token reads them while whoever holds it could write
/// profiles. A guest link, a share link, a member who only reads and an app approved to read do not.
/// </remarks>
internal static class PushTargetReadGuard
{
    public static bool MayRead(HttpContext httpContext)
    {
        var granted = httpContext.GetGrantedScopes();
        return Scope.Satisfies(granted, Scope.TherapyReadWrite)
            || (Scope.Satisfies(granted, Scope.TherapyRead)
                && OwnToken.Is(httpContext.GetAuthContext())
                && CredentialHolder.Holds(httpContext, Scope.TherapyReadWrite));
    }

    public static Profile Redact(Profile profile, HttpContext httpContext) =>
        MayRead(httpContext) ? profile : profile.WithoutPushTarget();

    public static List<Profile> Redact(IEnumerable<Profile> profiles, HttpContext httpContext) =>
        MayRead(httpContext) ? [.. profiles] : [.. profiles.Select(profile => profile.WithoutPushTarget())];

    public static TherapySettings Redact(TherapySettings settings, HttpContext httpContext) =>
        MayRead(httpContext) ? settings : settings.WithoutPushTarget();

    public static List<TherapySettings> Redact(IEnumerable<TherapySettings> settings, HttpContext httpContext) =>
        MayRead(httpContext) ? [.. settings] : [.. settings.Select(row => row.WithoutPushTarget())];

    public static RemoteControlRegistration Redact(RemoteControlRegistration registration, HttpContext httpContext) =>
        MayRead(httpContext) ? registration : registration.WithoutPushTarget();
}
