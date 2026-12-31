using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// Asks <see cref="Scope.DevicesReadWrite"/> of a treatment write that carries a site, as
/// <see cref="Controllers.V4.Devices.SitePlacementController"/> asks it: the site is stored as a record of its own. A
/// treatment without one needs the treatments scope of its endpoint alone.
/// </summary>
internal static class SiteWriteScope
{
    public static ObjectResult? RefuseSite(this ControllerBase controller, params IEnumerable<SiteRequest?> sites) =>
        sites.Any(site => site is not null) && !controller.HttpContext.HasScope(Scope.DevicesReadWrite)
            ? controller.ForbiddenForScope(Scope.DevicesReadWrite)
            : null;
}
