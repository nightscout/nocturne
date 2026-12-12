using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Models.Authorization;
using V1 = Nocturne.API.Controllers.V1;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// An OAuth grant holding a known client's typical scopes can make the writes that client makes. The
/// portal's key guide renders its tables from the same typical scopes.
/// </summary>
public class KnownClientWriteScopesTests
{
    private const string Aaps = "info.nightscout.androidaps";
    private const string Loop = "org.loopkit.loop";

    public static TheoryData<string, Type, string> Writes() => new()
    {
        { Aaps, typeof(EntriesController), nameof(EntriesController.CreateEntries) },
        { Aaps, typeof(TreatmentsController), nameof(TreatmentsController.CreateTreatments) },
        { Aaps, typeof(DeviceStatusController), nameof(DeviceStatusController.CreateDeviceStatus) },
        { Aaps, typeof(ProfileController), nameof(ProfileController.CreateProfile) },
        { Aaps, typeof(ProfileController), nameof(ProfileController.UpdateProfile) },
        { Aaps, typeof(SettingsController), nameof(SettingsController.CreateSettings) },
        { Aaps, typeof(SettingsController), nameof(SettingsController.UpdateSettings) },
        { Aaps, typeof(SettingsController), nameof(SettingsController.PatchSettings) },
        { Aaps, typeof(FoodController), nameof(FoodController.CreateFood) },
        { Aaps, typeof(FoodController), nameof(FoodController.UpdateFood) },
        { Loop, typeof(V1.EntriesController), nameof(V1.EntriesController.CreateEntries) },
        { Loop, typeof(V1.TreatmentsController), nameof(V1.TreatmentsController.CreateTreatments) },
        { Loop, typeof(V1.TreatmentsController), nameof(V1.TreatmentsController.DeleteTreatment) },
        { Loop, typeof(V1.DeviceStatusController), nameof(V1.DeviceStatusController.CreateDeviceStatus) },
        { Loop, typeof(V1.ProfileController), nameof(V1.ProfileController.CreateProfiles) },
        { Loop, typeof(V1.ProfileController), nameof(V1.ProfileController.UpdateProfile) },
    };

    [Theory]
    [MemberData(nameof(Writes))]
    public void A_grant_with_the_typical_scopes_can_make_the_writes_the_client_makes(
        string softwareId, Type controller, string action) =>
        Decide(softwareId, controller, action).Should().BeNull();

    [Fact]
    public void AAPS_does_not_hold_the_settings_listing_scope()
    {
        Decide(Aaps, typeof(SettingsController), nameof(SettingsController.GetSettings))
            .Should().BeOfType<ScopeForbiddenResult>();
    }

    [Fact]
    public void Loop_does_not_hold_the_food_write_scope()
    {
        Decide(Loop, typeof(FoodController), nameof(FoodController.CreateFood))
            .Should().BeOfType<ScopeForbiddenResult>();
    }

    private static IActionResult? Decide(string softwareId, Type controller, string action)
    {
        var granted = Scope.Normalize(KnownOAuthClients.MatchBySoftwareId(softwareId)!.TypicalScopes);
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true };
        httpContext.Items["GrantedScopes"] = granted;
        var context = new AuthorizationFilterContext(
            new ActionContext(httpContext, new RouteData(), new ActionDescriptor()),
            []);

        controller.GetMethod(action)!.GetCustomAttribute<RequireScopeAttribute>()!.OnAuthorization(context);

        return context.Result;
    }
}
