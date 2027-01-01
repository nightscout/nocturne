using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// A remote person's session (<see cref="AuthType.RemoteSession"/>) is refused wherever only the
/// account holder may act. The actions are discovered from the controllers, so one added later is
/// refused or fails here; the lists hold only what is deliberately open.
/// </summary>
[Trait("Category", "Unit")]
public class RemoteSessionRefusalTests
{
    private const string Api = "src/API/Nocturne.API/";

    /// <summary>
    /// The actions behind <see cref="RequireInteractiveSessionAttribute"/> that admit a remote person's
    /// session, keyed <c>Controller.Action</c>, each with the reason it names.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, RemoteSessionOpening> Opened =
        new Dictionary<string, RemoteSessionOpening>(StringComparer.Ordinal)
        {
            // Alert destinations for a follower from another server are added on this one; the link
            // gives no way to sign in.
            ["ChatIdentityController.ClaimLink"] = RemoteSessionOpening.ChatLinkClaim,
        };

    /// <summary>
    /// The members that ask <see cref="RequireInteractiveSessionAttribute.Refuses"/> in their body, each
    /// with what a remote person's session gets there. The body check has no opening, so every one
    /// treats that session as it treats a delegated credential.
    /// </summary>
    private static readonly AllowlistFence BodyChecks = new(
        "a body that asks RequireInteractiveSessionAttribute.Refuses decides what a remote person's session may do there",
        new Dictionary<string, string>
        {
            [Api + "Controllers/Authentication/OAuthController.cs: OAuthController.ApprovedScopesAsync"] =
                "is not told what it approved for an app: it may not approve one",
            [Api + "Controllers/Authentication/OAuthController.cs: OAuthController.Authorize"] =
                "is asked before an app is given access, as a person who has not approved it yet is",
            [Api + "Controllers/Authentication/PendingIdentityLinkController.cs: PendingIdentityLinkController.Get"] =
                "reads the provider's name only: it is no account of this server, so there is nothing it may be asked",
            [Api + "Controllers/V4/Analytics/GoalsController.cs: GoalsController.CredentialActsAsOwner"] =
                "only proposes a goal: it never holds full access, which is what lets a refused credential act as the owner",
            [Api + "Controllers/V4/ClientDevices/ClientDevicesController.cs: ClientDevicesController.Revoke"] =
                "may not end the access of an alert screen, which only an account holder pairs",
            [Api + "Controllers/V4/Connectors/ConfigurationController.cs: ConfigurationController.IsGuarded"] =
                "held by the delegated configuration guard, as a member who may set up data sources but not run the site is",
            [Api + "Controllers/V4/Connectors/ConfigurationController.cs: ConfigurationController.SaveSecrets"] =
                "may not adopt another member's stored secrets",
            [Api + "Controllers/V4/TimezoneTimelineController.cs: TimezoneTimelineController.Recorrect"] =
                "its re-corrections count against the rate limit of a delegated credential's connector syncs",
            [Api + "Controllers/V4/Platform/SupportController.cs: SupportController.FindReporterAsync"] =
                "its support report names nobody, since the account it would name is another server's",
            [Api + "Extensions/HttpContextExtensions.cs: HttpContextExtensions.MayKeepDeviceCredentials"] =
                "may not keep a device credential past its maker's end",
            [Api + "Authorization/RequireInteractiveSessionAttribute.cs: RequireInteractiveSessionAttribute.OnAuthorization"] =
                "the gate itself, which asks before its openings are read",
            [Api + "RateLimiting/DelegatedConnectorSyncLimiter.cs: LimitDelegatedConnectorSyncAttribute.OnActionExecutionAsync"] =
                "its connector syncs are rate limited as a delegated credential's are",
        },
        AllowlistFence.Using(typeof(RequireInteractiveSessionAttribute), nameof(RequireInteractiveSessionAttribute.Refuses)));

    /// <summary>
    /// The actions an account holder of this server takes for themselves, which no scope or interactive
    /// gate refuses to a remote person's session, so it is refused by name, each with its reason.
    /// <c>SessionsController</c> is not here: a remote person lists and revokes the sessions it holds on
    /// this server.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> DeniedByName = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["MyTenantsController.CreateTenant"] = "makes a site, which only an account holder of this server owns",
        ["TenantController.Create"] = "makes a site, which only an account holder of this server owns",
        ["MemberInviteController.AcceptInvite"] = "joins by an invite, a membership that would outlast the link to the home server",
        ["MembershipRequestController.CreateRequest"] = "asks to join, for a membership that would outlast the link to the home server",
        ["TenantCreationInviteController.Redeem"] = "makes a site from a creation link, which only an account holder of this server owns",
        ["ClientDevicesController.Register"] =
            "registers a device to be sent alerts and actions; where a remote person is sent them is not decided here",
        ["AvatarController.Upload"] = "sets a picture, which for a remote account belongs to its home server",
        ["AvatarController.Delete"] = "removes a picture, which for a remote account belongs to its home server",
    };

    private static IReadOnlyList<(Type Controller, MethodInfo Action)> Actions() =>
        ControllerActionReflection.GetControllers()
            .SelectMany(c => ControllerActionReflection.GetActionMethods(c).Select(a => (c, a)))
            .ToList();

    private static IReadOnlyList<(Type Controller, MethodInfo Action)> InteractiveActions() =>
        Actions().Where(x => Carries<RequireInteractiveSessionAttribute>(x.Controller, x.Action)).ToList();

    private static bool Carries<T>(Type controller, MethodInfo action) where T : Attribute =>
        action.GetCustomAttribute<T>() is not null || controller.GetCustomAttribute<T>() is not null;

    private static string NameOf(Type controller, MethodInfo action) => $"{controller.Name}.{action.Name}";

    [Fact]
    public void TheDiscoveryFindsTheCredentialSurface()
    {
        var found = InteractiveActions().Select(x => NameOf(x.Controller, x.Action)).ToHashSet();

        found.Should().Contain(
        [
            "PasskeyController.RegisterOptions", "PasskeyController.RegisterComplete",
            "PasskeyController.RegenerateRecoveryCodes", "TotpController.Setup", "TotpController.VerifySetup",
            "TrustedDevicesController.List", "OidcController.Link", "OidcController.LinkCallback",
            "DirectGrantController.Create", "OAuthController.ApproveConsent", "OAuthController.DeviceApprove",
            "MemberRecoveryController.IssueRecoveryCode", "RecoveryEmailController.SetRecoveryEmail",
            "EmailConfirmationController.Send", "GuestLinkController.CreateGuestLink",
            "MemberInviteController.CreateInvite", "TeamsController.CreateTeam", "TeamsController.AcceptInvite",
        ]);
    }

    [Fact]
    public void EveryActionBehindTheInteractiveGate_RefusesARemoteSession_ButTheOpenedOnes()
    {
        var admitted = InteractiveActions()
            .Where(x => RunInteractiveGate(x.Controller, x.Action, RemoteSession()) is null)
            .Select(x => NameOf(x.Controller, x.Action))
            .ToList();

        admitted.Should().BeEquivalentTo(
            Opened.Keys,
            "a remote person's session is no account holder's; open an action to it only with [OpenToRemoteSession] and list it here with its reason");
    }

    [Fact]
    public void TheOpenedActions_AreTheListedOnes_AndStandBehindTheGate()
    {
        var carrying = Actions()
            .Select(x => (Name: NameOf(x.Controller, x.Action), x.Controller, x.Action,
                Opening: x.Action.GetCustomAttribute<OpenToRemoteSessionAttribute>()))
            .Where(x => x.Opening is not null)
            .ToList();

        carrying.ToDictionary(x => x.Name, x => x.Opening!.Opening).Should().BeEquivalentTo(Opened);
        carrying.Should().OnlyContain(
            x => Carries<RequireInteractiveSessionAttribute>(x.Controller, x.Action),
            "the opening is read by the interactive gate and by nothing else");
    }

    /// <summary>The opening lets through a remote person's own session and nothing it did not before.</summary>
    [Fact]
    public void AnOpening_AdmitsNoOtherRefusedCaller()
    {
        var (controller, action) = (typeof(ChatIdentityController), typeof(ChatIdentityController).GetMethod(nameof(ChatIdentityController.ClaimLink))!);

        foreach (var authType in Enum.GetValues<AuthType>().Except([AuthType.SessionCookie, AuthType.LegacyJwt, AuthType.RemoteSession]))
        {
            RunInteractiveGate(controller, action, new AuthContext { IsAuthenticated = true, AuthType = authType, SubjectId = Guid.CreateVersion7() })
                .Should().BeOfType<ForbidResult>($"{authType} is a delegated credential");
        }

        var handedOff = RemoteSession();
        handedOff.IsHandedOff = true;
        RunInteractiveGate(controller, action, handedOff).Should().BeOfType<ForbidResult>();
        RunInteractiveGate(controller, action, RemoteSession()).Should().BeNull();
    }

    [Fact]
    public void ABodyCheck_RefusesARemoteSession()
    {
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = RemoteSession();

        RequireInteractiveSessionAttribute.Refuses(http).Should().BeTrue();
        RequireInteractiveSessionAttribute.IsHandedOff(http).Should().BeFalse(
            "signing in does not make a remote person the account holder, so it is not asked to");
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void OnlyTheListedMembersAskTheGateInTheirBody()
    {
        BodyChecks.ShouldAdmitOnlyTheListed("list a new member with what that session gets there");
        BodyChecks.ShouldHaveNoStaleEntry();
    }

    [Theory]
    [InlineData("using Nocturne.API.Authorization;\nclass Elsewhere { bool M(HttpContext c) => RequireInteractiveSessionAttribute.Refuses(c); }")]
    [InlineData("using Gate = Nocturne.API.Authorization.RequireInteractiveSessionAttribute;\nclass Elsewhere { bool M(HttpContext c) => Gate.Refuses(c); }")]
    [InlineData("using static Nocturne.API.Authorization.RequireInteractiveSessionAttribute;\nclass Elsewhere { bool M(HttpContext c) => Refuses(c); }")]
    [InlineData("using Nocturne.API.Authorization;\nclass Elsewhere { Func<HttpContext, bool> M() => RequireInteractiveSessionAttribute.Refuses; }")]
    [Trait("Category", "Guard")]
    public void ABodyCheckInAnUnlistedMemberIsReported(string source)
    {
        var elsewhere = new SourceFile(Api + "Controllers/V4/Elsewhere.cs", source);

        BodyChecks.Unlisted(elsewhere).Should().Equal(Api + "Controllers/V4/Elsewhere.cs: Elsewhere.M");
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void AnotherGatesRefusalIsNotABodyCheck() =>
        BodyChecks.FoundIn(new SourceFile(
                "src/X.cs", "using Nocturne.API.Authorization;\nclass C { bool M(HttpContext c) => DenyRemoteSessionAttribute.Refuses(c); }"))
            .Should().BeEquivalentTo(MemberUses.None);

    [Fact]
    public void TheActionsAnAccountHolderTakesForThemselves_RefuseARemoteSession()
    {
        var carrying = Actions()
            .Where(x => Carries<DenyRemoteSessionAttribute>(x.Controller, x.Action))
            .Select(x => NameOf(x.Controller, x.Action))
            .ToList();

        carrying.Should().BeEquivalentTo(DeniedByName.Keys);
    }

    public static TheoryData<AuthType> CredentialTypes => new(Enum.GetValues<AuthType>());

    [Theory]
    [MemberData(nameof(CredentialTypes))]
    public void DenyRemoteSession_RefusesOnlyARemoteSession(AuthType authType)
    {
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, AuthType = authType, SubjectId = Guid.CreateVersion7() };
        var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);

        new DenyRemoteSessionAttribute().OnAuthorization(context);

        (context.Result is ForbidResult).Should().Be(authType == AuthType.RemoteSession);
    }

    [Fact]
    public void DenyRemoteSession_LeavesAnUnauthenticatedCallerToTheAction()
    {
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = false, AuthType = AuthType.RemoteSession };

        DenyRemoteSessionAttribute.Refuses(http).Should().BeFalse();
    }

    private static AuthContext RemoteSession() =>
        new() { IsAuthenticated = true, AuthType = AuthType.RemoteSession, SubjectId = Guid.CreateVersion7() };

    /// <summary>Runs the gate as MVC does for the action: with the action's and its controller's attributes as endpoint metadata.</summary>
    private static IActionResult? RunInteractiveGate(Type controller, MethodInfo action, AuthContext auth)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddMvcCore().Services.BuildServiceProvider(),
        };
        http.Items["AuthContext"] = auth;
        var descriptor = new ActionDescriptor
        {
            EndpointMetadata = [.. controller.GetCustomAttributes(inherit: true), .. action.GetCustomAttributes(inherit: true)],
        };
        var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), descriptor), []);

        new RequireInteractiveSessionAttribute().OnAuthorization(context);
        return context.Result;
    }
}
