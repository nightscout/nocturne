using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Health;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Models;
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
    private const string Trio = "org.nightscout.trio";
    private const string XDrip = "com.eveningoutpost.dexdrip";
    private const string HomeAssistant = "io.home-assistant.nocturne";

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
        { Trio, typeof(V1.EntriesController), nameof(V1.EntriesController.CreateEntries) },
        { Trio, typeof(V1.TreatmentsController), nameof(V1.TreatmentsController.CreateTreatments) },
        { Trio, typeof(V1.DeviceStatusController), nameof(V1.DeviceStatusController.CreateDeviceStatus) },
        { Trio, typeof(V1.ProfileController), nameof(V1.ProfileController.CreateProfiles) },
        { XDrip, typeof(V1.EntriesController), nameof(V1.EntriesController.CreateEntries) },
        { XDrip, typeof(V1.TreatmentsController), nameof(V1.TreatmentsController.CreateTreatments) },
        { XDrip, typeof(V1.TreatmentsController), nameof(V1.TreatmentsController.SaveTreatments) },
        { XDrip, typeof(V1.TreatmentsController), nameof(V1.TreatmentsController.DeleteTreatment) },
        { XDrip, typeof(V1.DeviceStatusController), nameof(V1.DeviceStatusController.CreateDeviceStatus) },
        { XDrip, typeof(V1.ActivityController), nameof(V1.ActivityController.CreateActivities) },
        { HomeAssistant, typeof(V1.EntriesController), nameof(V1.EntriesController.CreateEntries) },
        { HomeAssistant, typeof(V1.TreatmentsController), nameof(V1.TreatmentsController.CreateTreatments) },
        { HomeAssistant, typeof(V1.ActivityController), nameof(V1.ActivityController.CreateActivities) },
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

    /// <summary>The three activity shapes xDrip+ posts, each of which has a write scope of its own.</summary>
    [Theory]
    [InlineData("""{"type":"hr-bpm","bpm":60}""", Scope.HeartRateReadWrite)]
    [InlineData("""{"type":"steps-total","steps":1200}""", Scope.StepCountReadWrite)]
    [InlineData("""{"type":"motion-class","class":"walking"}""", Scope.TreatmentsReadWrite)]
    public void XDrip_can_write_each_activity_it_posts(string json, string scope)
    {
        var activity = JsonSerializer.Deserialize<Activity>(json)!;
        var decomposer = new ActivityDecomposer(
            Mock.Of<IActivityRecordRepository>(), Mock.Of<IStateSpanRepository>(), Mock.Of<ISleepService>(),
            Mock.Of<IDecomposedActivityKeys>(),
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance), TimeProvider.System, NullLogger<ActivityDecomposer>.Instance);

        decomposer.RequiredWriteScope(activity).Should().Be(scope);
        ActivityWriteScopeGuard.FindMissingScope([activity], decomposer, Granted(XDrip)).Should().BeNull();
    }

    [Theory]
    [InlineData(nameof(HomeAssistantHub.Subscribe))]
    [InlineData(nameof(HomeAssistantHub.Acknowledge))]
    public void Home_Assistant_can_call_each_method_of_its_hub(string method)
    {
        var accepted = typeof(HomeAssistantHub).GetMethod(method)!.GetCustomAttribute<HubScopeAttribute>()!.Scopes;

        accepted.Should().Contain(scope => Scope.Satisfies(Granted(HomeAssistant), scope));
    }

    private static IReadOnlySet<string> Granted(string softwareId) =>
        Scope.Normalize(KnownOAuthClients.MatchBySoftwareId(softwareId)!.TypicalScopes);

    private static IActionResult? Decide(string softwareId, Type controller, string action)
    {
        var granted = Granted(softwareId);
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
