using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Nocturne.API.Filters;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Filters;

/// <summary>A route that names its collection judges the scope for it before it says what is wrong with the query.</summary>
[Trait("Category", "Unit")]
public class LegacyQueryAttributeTests
{
    private const string BadFind = "?find[sgv][$foo]=1";

    [Theory]
    [InlineData("storage", "treatments", StatusCodes.Status403Forbidden)]
    [InlineData("echo", "Treatments", StatusCodes.Status403Forbidden)]
    [InlineData("storage", "activity", StatusCodes.Status403Forbidden)]
    [InlineData("storage", "entries", StatusCodes.Status400BadRequest)]
    public void ARouteNamedCollection_IsRefusedByItsScopeFirst(string key, string storage, int status) =>
        StatusOf(Run(new LegacyQueryAttribute { Counts = true }, BadFind, key, storage)).Should().Be(status);

    [Fact]
    public void AnUnknownCollection_IsLeftToTheAction() =>
        Run(new LegacyQueryAttribute(), "?find[sgv]=1", "storage", "unknown").Should().BeNull();

    private static int? StatusOf(IActionResult? result) => (result as ObjectResult)?.StatusCode;

    private static IActionResult? Run(LegacyQueryAttribute filter, string query, string key, string storage)
    {
        var http = new DefaultHttpContext { Request = { QueryString = new QueryString(query) } };
        http.Items["GrantedScopes"] = Scope.Normalize([Scope.GlucoseRead]);
        var context = new ActionExecutingContext(
            new ActionContext(http, new RouteData(new RouteValueDictionary { [key] = storage }), new ActionDescriptor()),
            [], new Dictionary<string, object?>(), new object());

        filter.OnActionExecuting(context);

        return context.Result;
    }
}
