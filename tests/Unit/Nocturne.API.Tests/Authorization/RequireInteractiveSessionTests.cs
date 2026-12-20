using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Controllers.V4.AppBuilds;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Controllers.V4.Relay;
using Nocturne.API.Controllers.V4.Wrapped;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// Pins which endpoints only the account holder's own sign-in may call, and what the filter admits.
/// </summary>
/// <remarks>
/// A reflection test for the same reason as <see cref="DemoSubjectGatedEndpointsTests"/>: the
/// failure being guarded is the attribute going missing from one action.
/// </remarks>
[Trait("Category", "Unit")]
public class RequireInteractiveSessionTests
{
    public static TheoryData<Type, string> GatedEndpoints => new()
    {
        { typeof(DirectGrantController), nameof(DirectGrantController.Create) },
        { typeof(DirectGrantController), nameof(DirectGrantController.List) },
        { typeof(DirectGrantController), nameof(DirectGrantController.GetScopeOptions) },
        { typeof(DirectGrantController), nameof(DirectGrantController.Revoke) },
        { typeof(DirectGrantController), nameof(DirectGrantController.Keep) },

        { typeof(EmailConfirmationController), nameof(EmailConfirmationController.Send) },

        { typeof(TrustedDevicesController), nameof(TrustedDevicesController.List) },
        { typeof(TrustedDevicesController), nameof(TrustedDevicesController.Revoke) },
        { typeof(TrustedDevicesController), nameof(TrustedDevicesController.RevokeAll) },

        { typeof(OAuthController), nameof(OAuthController.ApproveConsent) },
        { typeof(OAuthController), nameof(OAuthController.DeviceApprove) },
        { typeof(OAuthController), nameof(OAuthController.GetGrants) },
        { typeof(OAuthController), nameof(OAuthController.DeleteGrant) },
        { typeof(OAuthController), nameof(OAuthController.UpdateGrant) },

        { typeof(PasskeyController), nameof(PasskeyController.RegisterOptions) },
        { typeof(PasskeyController), nameof(PasskeyController.RegisterComplete) },
        { typeof(PasskeyController), nameof(PasskeyController.RemoveCredential) },
        { typeof(PasskeyController), nameof(PasskeyController.RegenerateRecoveryCodes) },

        { typeof(TotpController), nameof(TotpController.Setup) },
        { typeof(TotpController), nameof(TotpController.VerifySetup) },
        { typeof(TotpController), nameof(TotpController.RemoveCredential) },

        { typeof(OidcController), nameof(OidcController.Link) },
        { typeof(OidcController), nameof(OidcController.LinkCallback) },
        { typeof(OidcController), nameof(OidcController.UnlinkIdentity) },
        { typeof(PendingIdentityLinkController), nameof(PendingIdentityLinkController.Add) },
        { typeof(PendingIdentityLinkController), nameof(PendingIdentityLinkController.Decline) },

        { typeof(ChatIdentityController), nameof(ChatIdentityController.ClaimLink) },
        { typeof(RelayDiscordController), nameof(RelayDiscordController.AuthorizeRelayDiscord) },
        { typeof(RelayDiscordController), nameof(RelayDiscordController.ReadRelayDiscordClaim) },
        { typeof(ConnectedAppsController), nameof(ConnectedAppsController.Revoke) },
        { typeof(CustomReportsController), nameof(CustomReportsController.CreateCustomReport) },
        { typeof(CustomReportsController), nameof(CustomReportsController.UpdateCustomReport) },
        { typeof(CustomReportsController), nameof(CustomReportsController.DeleteCustomReport) },
        { typeof(ExerciseAdjustmentsController), nameof(ExerciseAdjustmentsController.SaveExerciseAdjustments) },
        { typeof(ServicesController), nameof(ServicesController.GetConnections) },
        { typeof(GuestLinkController), nameof(GuestLinkController.CreateGuestLink) },
        { typeof(ShareLinkController), nameof(ShareLinkController.RevealShareLink) },
        { typeof(ShareLinkController), nameof(ShareLinkController.RotateShareLink) },
        { typeof(ShareLinkController), nameof(ShareLinkController.SetShareLinkScopes) },
        { typeof(ShareLinkController), nameof(ShareLinkController.SetShareLinkFullHistory) },
        { typeof(MemberInviteController), nameof(MemberInviteController.CreateInvite) },
        { typeof(MemberInviteController), nameof(MemberInviteController.StepDown) },
        { typeof(MemberRecoveryController), nameof(MemberRecoveryController.IssueRecoveryCode) },
        { typeof(RecoveryEmailController), nameof(RecoveryEmailController.GetRecoveryEmail) },
        { typeof(RecoveryEmailController), nameof(RecoveryEmailController.SetRecoveryEmail) },
        { typeof(RecoveryEmailController), nameof(RecoveryEmailController.DeleteRecoveryEmail) },

        // A public year-in-review link publishes health data to anyone who holds it, like the share link.
        { typeof(WrappedLinksController), nameof(WrappedLinksController.GetLinks) },
        { typeof(WrappedLinksController), nameof(WrappedLinksController.CreateStoryLink) },
        { typeof(WrappedLinksController), nameof(WrappedLinksController.CreateCardLink) },
        { typeof(WrappedLinksController), nameof(WrappedLinksController.DeleteLink) },
        // The snapshot a create would publish, read only to draw that create's uploads.
        { typeof(WrappedLinksController), nameof(WrappedLinksController.GetSnapshot) },

        // A person's own flag rules, set from their own sign-in.
        { typeof(FlagRulesController), nameof(FlagRulesController.GetFlagRules) },
        { typeof(FlagRulesController), nameof(FlagRulesController.GetFlagRuleFacts) },
        { typeof(FlagRulesController), nameof(FlagRulesController.CreateFlagRule) },
        { typeof(FlagRulesController), nameof(FlagRulesController.UpdateFlagRule) },
        { typeof(FlagRulesController), nameof(FlagRulesController.DeleteFlagRule) },
        { typeof(FlagRulesController), nameof(FlagRulesController.GetTeamFlagRules) },
        { typeof(FlagRulesController), nameof(FlagRulesController.PreviewFlagRule) },
        { typeof(FlagRulesController), nameof(FlagRulesController.CreateTeamFlagRule) },
        { typeof(FlagRulesController), nameof(FlagRulesController.UpdateTeamFlagRule) },
        { typeof(FlagRulesController), nameof(FlagRulesController.DeleteTeamFlagRule) },
        { typeof(PeopleViewsController), nameof(PeopleViewsController.GetPeopleViews) },
        { typeof(PeopleViewsController), nameof(PeopleViewsController.CreatePeopleView) },
        { typeof(PeopleViewsController), nameof(PeopleViewsController.UpdatePeopleView) },
        { typeof(PeopleViewsController), nameof(PeopleViewsController.DeletePeopleView) },
        { typeof(PeopleViewsController), nameof(PeopleViewsController.ReorderPeopleViews) },

        // Which notices the person's own bell shows. A key or an app acting for them must not hide a notice
        // such as the one that tells them to replace that key.
        { typeof(NotificationsController), nameof(NotificationsController.SetBellSetting) },

        // A team is run by a person, never by a key or a device token.
        { typeof(TeamsController), nameof(TeamsController.GetMyTeams) },
        { typeof(TeamsController), nameof(TeamsController.CreateTeam) },
        { typeof(TeamsController), nameof(TeamsController.GetTeam) },
        { typeof(TeamsController), nameof(TeamsController.GetTeamPersonStaff) },
        { typeof(TeamsController), nameof(TeamsController.RenameTeam) },
        { typeof(TeamsController), nameof(TeamsController.RemoveManager) },
        { typeof(TeamsController), nameof(TeamsController.CreateManagerInvite) },
        { typeof(TeamsController), nameof(TeamsController.RevokeManagerInvite) },
        { typeof(TeamsController), nameof(TeamsController.GetInviteInfo) },
        { typeof(TeamsController), nameof(TeamsController.AcceptInvite) },
        { typeof(TeamsController), nameof(TeamsController.DeleteTeam) },
        { typeof(TeamsController), nameof(TeamsController.CreateAccessLink) },
        { typeof(TeamsController), nameof(TeamsController.RevokeAccessLink) },
        { typeof(TeamsController), nameof(TeamsController.CreateStaffInvite) },
        { typeof(TeamsController), nameof(TeamsController.RevokeStaffInvite) },
        { typeof(TeamsController), nameof(TeamsController.GetStaffInviteInfo) },
        { typeof(TeamsController), nameof(TeamsController.AcceptStaffInvite) },
        { typeof(TeamsController), nameof(TeamsController.UpdateStaff) },
        { typeof(TeamsController), nameof(TeamsController.RemoveStaff) },
        { typeof(TeamsController), nameof(TeamsController.CreateGroup) },
        { typeof(TeamsController), nameof(TeamsController.RenameGroup) },
        { typeof(TeamsController), nameof(TeamsController.DeleteGroup) },
        { typeof(TeamsController), nameof(TeamsController.RemoveGroupPerson) },
        { typeof(TeamsController), nameof(TeamsController.AddGroupMembers) },
        { typeof(TeamsController), nameof(TeamsController.RemoveGroupStaff) },
        { typeof(TeamsController), nameof(TeamsController.SetStaffReach) },

        // Giving a team access to a site is the owner's own decision, made in their own session.
        { typeof(TeamsController), nameof(TeamsController.GetAccessLinkInfo) },
        { typeof(TeamsController), nameof(TeamsController.ApproveAccessLink) },

        // A build writes a signing-key secret to, and starts a run in, the person's own GitHub account.
        { typeof(AppBuildsController), nameof(AppBuildsController.GetAppBuildsStatus) },
        { typeof(AppBuildsController), nameof(AppBuildsController.BeginAppBuildLink) },
        { typeof(AppBuildsController), nameof(AppBuildsController.CompleteAppBuildLink) },
        { typeof(AppBuildsController), nameof(AppBuildsController.GetAppBuildRepositories) },
        { typeof(AppBuildsController), nameof(AppBuildsController.ChooseAppBuildRepository) },
        { typeof(AppBuildsController), nameof(AppBuildsController.GetAppBuildSecretKey) },
        { typeof(AppBuildsController), nameof(AppBuildsController.PutAppBuildSecret) },
        { typeof(AppBuildsController), nameof(AppBuildsController.DispatchAppBuild) },
        { typeof(AppBuildsController), nameof(AppBuildsController.GetAppBuildRuns) },
        { typeof(AppBuildsController), nameof(AppBuildsController.GetAppBuildRun) },
        { typeof(AppBuildsController), nameof(AppBuildsController.UnlinkAppBuild) },
    };

    [Theory]
    [MemberData(nameof(GatedEndpoints))]
    public void Endpoint_RequiresAnInteractiveSession(Type controller, string action)
    {
        var method = controller.GetMethod(action, BindingFlags.Public | BindingFlags.Instance)!;

        (method.GetCustomAttribute<RequireInteractiveSessionAttribute>() is not null
            || controller.GetCustomAttribute<RequireInteractiveSessionAttribute>() is not null)
            .Should().BeTrue($"{controller.Name}.{action} manages credentials or sign-in factors");
    }

    [Fact]
    public void EveryActionCarryingTheAttribute_IsListed()
    {
        var carrying = typeof(RequireInteractiveSessionAttribute).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any())
                .Where(m => m.GetCustomAttribute<RequireInteractiveSessionAttribute>() is not null
                    || t.GetCustomAttribute<RequireInteractiveSessionAttribute>() is not null)
                .Select(m => (t, m.Name)))
            .ToHashSet();

        var listed = GatedEndpoints.Select(row => ((Type)row[0], (string)row[1])).ToHashSet();

        carrying.Should().BeEquivalentTo(listed);
    }

    /// <summary>
    /// Every credential type, and whether the filter admits it: only the ones a person's own sign-in
    /// produces are admitted. <see cref="AuthType.LegacyJwt"/> is a session token presented as a
    /// bearer; a JWT exchanged from an access token carries its grant and resolves as
    /// <see cref="AuthType.OAuthAccessToken"/>.
    /// </summary>
    private static readonly IReadOnlyDictionary<AuthType, bool> AdmittedByCredentialType =
        new Dictionary<AuthType, bool>
        {
            [AuthType.None] = false,
            [AuthType.SessionCookie] = true,
            [AuthType.LegacyJwt] = true,
            [AuthType.ApiKey] = false,
            [AuthType.DirectGrant] = false,
            [AuthType.OAuthAccessToken] = false,
            [AuthType.Guest] = false,
            [AuthType.InstanceKey] = false,
            [AuthType.PlatformAccess] = false,
            [AuthType.RemoteSession] = false,
        };

    public static TheoryData<AuthType> CredentialTypes => new(Enum.GetValues<AuthType>());

    [Fact]
    public void EveryCredentialType_IsClassified() =>
        AdmittedByCredentialType.Keys.Should().BeEquivalentTo(Enum.GetValues<AuthType>());

    [Theory]
    [MemberData(nameof(CredentialTypes))]
    public void OnlyASignInCredential_IsAdmitted(AuthType authType)
    {
        var result = Run(new AuthContext
        {
            IsAuthenticated = true, AuthType = authType, SubjectId = Guid.CreateVersion7(),
        });

        if (AdmittedByCredentialType.GetValueOrDefault(authType))
        {
            result.Should().BeNull();
        }
        else
        {
            result.Should().BeOfType<ForbidResult>();
        }
    }

    /// <summary>
    /// The filter, the membership resolver and the overview all read one set, so a credential type
    /// cannot reach one of them and not the others. The resolver widens a membership holding
    /// everything to the administrative permissions only for a type in that set.
    /// </summary>
    [Theory]
    [MemberData(nameof(CredentialTypes))]
    public void TheFilterTheResolverAndTheOverviewAgree_OnEveryCredentialType(AuthType authType)
    {
        var auth = new AuthContext { IsAuthenticated = true, AuthType = authType, SubjectId = Guid.CreateVersion7() };
        var signIn = SessionCredentials.SignIn.Contains(authType);

        (Run(auth) is null).Should().Be(signIn, "the filter admits exactly the sign-in types");
        OverviewCredential.Admits(auth).Should().Be(signIn);
        MemberScopeResolver.Resolve(
                new HashSet<string> { Scope.FullAccess }, authType, new HashSet<string>())
            .Intersect(Scope.AdministrativePermissions).Any().Should().Be(signIn);
    }

    /// <summary>
    /// A session redeemed from a login code is a sign-in credential type that someone else
    /// started, so it is refused, with the code the web answers by asking the member to sign in.
    /// </summary>
    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.LegacyJwt)]
    public void HandedOffSession_IsRefusedWithSignInRequired(AuthType authType)
    {
        var result = Run(new AuthContext
        {
            IsAuthenticated = true, AuthType = authType, SubjectId = Guid.CreateVersion7(), IsHandedOff = true,
        });

        var refusal = result.Should().BeOfType<ObjectResult>().Subject;
        refusal.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        refusal.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions["code"].Should().Be(RequireInteractiveSessionAttribute.SignInRequiredCode);
    }

    /// <summary>
    /// Left to the action: the recovery session a spent recovery code mints is not an
    /// authenticated credential, and the registration endpoints must still admit it.
    /// </summary>
    [Fact]
    public void UnauthenticatedRequest_IsLeftToTheAction() =>
        Run(new AuthContext { IsAuthenticated = false }).Should().BeNull();

    private static IActionResult? Run(AuthContext auth)
    {
        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddMvcCore().Services.BuildServiceProvider(),
        };
        httpContext.Items["AuthContext"] = auth;

        var context = new AuthorizationFilterContext(
            new ActionContext(httpContext, new RouteData(), new ActionDescriptor()),
            []);

        new RequireInteractiveSessionAttribute().OnAuthorization(context);
        return context.Result;
    }
}
