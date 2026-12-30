using Nocturne.API.Extensions;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Authorization;

/// <summary>
/// Who reads the sites of injections. Each one tells that a dose was given and when, so it takes
/// <see cref="Scope.TreatmentsRead"/> on top of the devices scope that covers the other sites. A caller without it is
/// answered as if no injection site was recorded, and is refused what is about injections alone: that refusal is the
/// same whether or not there is one.
/// </summary>
internal static class InjectionSiteReadAccess
{
    public static bool Allows(HttpContext httpContext) => httpContext.HasScope(Scope.TreatmentsRead);

    public static bool Allows(HttpContext httpContext, SitePlacementKind kind) =>
        kind != SitePlacementKind.Injection || Allows(httpContext);
}
