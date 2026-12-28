using Nocturne.API.Extensions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.TestDoubles;

internal static class AlertRuleAuthors
{
    /// <summary>Gives <paramref name="controller"/> a caller who may read what every condition tests.</summary>
    public static AlertRulesController AsOwner(this AlertRulesController controller)
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controller.HttpContext.Items[AuthContextKeys.GrantedScopes] = new HashSet<string> { Scope.FullAccess };
        return controller;
    }
}
