using Nocturne.API.Extensions;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Alerts;

/// <summary>Who a request that records an alarm receipt acts as.</summary>
public static class AlertRequestActor
{
    /// <summary>
    /// The actor a request records as, from its credential and never from its body: the public link,
    /// a guest link's grant, or the member's own subject. Null when the caller is none of these.
    /// </summary>
    /// <remarks>
    /// A guest session carries the data owner in <see cref="AuthContext.ActingAsSubjectId"/>, so a
    /// guest is named by its grant, never by <see cref="AuthContext.EffectiveSubjectId"/>: that
    /// would record the owner as having seen it.
    /// </remarks>
    public static AlertActor? Of(HttpContext context)
    {
        var auth = context.GetAuthContext();
        if (context.IsShareAccess())
            return auth?.SubjectId is { } publicSubject ? new(AlertActorKind.PublicLink, publicSubject) : null;

        if (auth is not { IsAuthenticated: true })
            return null;

        if (auth.AuthType == AuthType.Guest)
            return context.GetGrantId() is { } grant ? new(AlertActorKind.Guest, grant) : null;

        return auth.SubjectId is { } subject ? new(AlertActorKind.Member, subject) : null;
    }
}
