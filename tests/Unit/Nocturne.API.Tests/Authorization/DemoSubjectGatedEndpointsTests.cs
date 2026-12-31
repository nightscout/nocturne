using System.Reflection;
using FluentAssertions;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Controllers.V2;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Controllers.V4.AppPush;
using Nocturne.API.Controllers.V4.Account;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Controllers.V4.Profiles;
using Xunit;
using V4NotificationsController = Nocturne.API.Controllers.V4.Monitoring.NotificationsController;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// Pins which endpoints refuse the demo tenant's shared visitor account.
/// </summary>
/// <remarks>
/// The premise is in <see cref="DenyDemoSubjectAttribute"/>. Two classes of endpoint must refuse
/// that subject, and neither is protected by a tenant permission check — one because there is no
/// tenant in the request to check against, the other because the demo member legitimately holds
/// the permission involved:
/// <list type="bullet">
/// <item><b>Acting as a platform user</b> — creating a tenant, accepting an invite,
/// requesting membership, minting a subject. Covered by
/// <see cref="DenyDemoSubjectAttributeTests"/> for the filter's own behaviour.</item>
/// <item><b>Accumulating state on the shared subject</b> — an external identity, a chat
/// binding, a guest link. One visitor attaches it, every later visitor reads it (the OIDC
/// identity DTO carries the linking person's <c>Email</c>) and can revoke it. Same leak
/// class as the visitor IPs that <c>DemoTenantService</c> keeps off the session rows.</item>
/// </list>
/// <para>
/// A reflection test rather than one per endpoint: the failure mode being guarded is an
/// attribute silently going missing, which a behavioural test on a different endpoint would
/// not notice. <c>GuestLinkController.ActivateGuestLink</c> is deliberately absent — it is
/// the outside guest redeeming a link, not a member acting.
/// </para>
/// </remarks>
public class DemoSubjectGatedEndpointsTests
{
    public static TheoryData<Type, string> GatedEndpoints => new()
    {
        // Acting as a platform user.
        { typeof(PlatformController), nameof(PlatformController.CreateTenant) },
        { typeof(MyTenantsController), nameof(MyTenantsController.CreateTenant) },
        { typeof(MemberInviteController), nameof(MemberInviteController.AcceptInvite) },
        { typeof(MembershipRequestController), nameof(MembershipRequestController.CreateRequest) },
        { typeof(AuthorizationController), nameof(AuthorizationController.CreateSubject) },
        { typeof(AuthorizationController), nameof(AuthorizationController.UpdateSubject) },

        // Every visitor of a demo is one account, so they would share the push tokens of an app.
        { typeof(AppPushTokensController), nameof(AppPushTokensController.GetAppPushTokens) },
        { typeof(AppPushTokensController), nameof(AppPushTokensController.RegisterAppPushToken) },
        { typeof(AppPushTokensController), nameof(AppPushTokensController.UpdateAppPushToken) },
        { typeof(AppPushTokensController), nameof(AppPushTokensController.RemoveAppPushToken) },
        { typeof(AppPushTokensController), nameof(AppPushTokensController.TurnOffLiveActivity) },

        // Teams. The shared subject would be a manager of every team any visitor made or joined,
        // and every later visitor could run them. What is open is in DemoSubjectTeamSurfaceTests.
        { typeof(TeamsController), nameof(TeamsController.CreateTeam) },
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
        // The demo subject owns the demo site, so it could give any team access to it.
        { typeof(TeamsController), nameof(TeamsController.GetAccessLinkInfo) },
        { typeof(TeamsController), nameof(TeamsController.ApproveAccessLink) },

        // Accumulating an external identity on the shared subject.
        { typeof(OidcController), nameof(OidcController.Link) },
        { typeof(OidcController), nameof(OidcController.LinkCallback) },
        { typeof(OidcController), nameof(OidcController.GetLinkedIdentities) },
        { typeof(OidcController), nameof(OidcController.UnlinkIdentity) },
        { typeof(PendingIdentityLinkController), nameof(PendingIdentityLinkController.Add) },
        { typeof(PendingIdentityLinkController), nameof(PendingIdentityLinkController.Decline) },

        // Chat identity bindings. The shared subject owns every visitor's binding, so one
        // visitor's Discord or Telegram binding is readable and revocable by all of them.
        { typeof(ChatIdentityController), nameof(ChatIdentityController.GetLinks) },
        { typeof(ChatIdentityController), nameof(ChatIdentityController.ClaimLink) },
        { typeof(ChatIdentityController), nameof(ChatIdentityController.RevokeLink) },

        // Guest links: credential-minting, and the demo member satisfies the
        // sharing.guest check by way of acting on its own subject, so excluding that
        // atom from the demo role achieves nothing here.
        { typeof(GuestLinkController), nameof(GuestLinkController.CreateGuestLink) },
        { typeof(GuestLinkController), nameof(GuestLinkController.GetGuestLinks) },
        { typeof(GuestLinkController), nameof(GuestLinkController.RevokeGuestLink) },
        { typeof(GuestLinkController), nameof(GuestLinkController.DismissGuestLink) },

        // Connector configuration names the host the server fetches from, and connector status
        // reports what came back — together, aiming a request from inside the deployment's
        // network and reading the result. tenant.settings is in the demo role, so a permission
        // check would pass.
        { typeof(ConfigurationController), nameof(ConfigurationController.SaveConfiguration) },
        { typeof(ConfigurationController), nameof(ConfigurationController.SaveSecrets) },
        { typeof(ConnectorStatusController), nameof(ConnectorStatusController.GetStatus) },

        // Tenant administration. tenant.settings is in the demo role, so the scope admits the
        // visitor, and the setting would follow every later one.
        { typeof(GlucoseProcessingSettingsController), nameof(GlucoseProcessingSettingsController.SetPreference) },
        { typeof(GlucoseProcessingSettingsController), nameof(GlucoseProcessingSettingsController.SetSourceDefaults) },
        { typeof(ExerciseAdjustmentsController), nameof(ExerciseAdjustmentsController.SaveExerciseAdjustments) },
        { typeof(PasskeyController), nameof(PasskeyController.CompleteOnboarding) },

        // The CareLink flow ends by writing the signed-in Medtronic username and country into the
        // tenant's connector configuration, which GET returns in the clear. The service guards that
        // write too, but Complete exchanges the visitor's code with Medtronic before it.
        { typeof(CareLinkConnectController), nameof(CareLinkConnectController.Start) },
        { typeof(CareLinkConnectController), nameof(CareLinkConnectController.Complete) },
        { typeof(CareLinkConnectController), nameof(CareLinkConnectController.Confirm) },
        { typeof(CareLinkConnectController), nameof(CareLinkConnectController.DesktopToken) },

        // The webhook tester posts to a caller-named destination from inside the deployment's
        // network. It carries no permission attribute at all, so [Authorize] is the whole gate.
        { typeof(WebhookSettingsController), nameof(WebhookSettingsController.TestWebhookSettings) },

        // An issue or a pull request is opened under the operator's own GitHub account.
        { typeof(SupportController), nameof(SupportController.CreateIssue) },
        { typeof(TranslationsController), nameof(TranslationsController.SubmitContribution) },
        { typeof(TranslationsController), nameof(TranslationsController.SubmitDrafts) },
        { typeof(ContentContributionsController), nameof(ContentContributionsController.SubmitContribution) },

        // Session management on a shared subject acts on other visitors' sessions, not the
        // caller's. List stays open — see TheSessionListStaysOpenWhileRevocationDoesNot.
        { typeof(SessionsController), nameof(SessionsController.Revoke) },
        { typeof(SessionsController), nameof(SessionsController.RevokeOthers) },

        // Units, formats, theme and the bell's switches persist on the shared subject, so one visitor's choice
        // follows every later one. The read stays open, as with the session list above.
        { typeof(UserPreferencesController), nameof(UserPreferencesController.UpdatePreferences) },
        { typeof(V4NotificationsController), nameof(V4NotificationsController.SetBellSetting) },
        { typeof(V4NotificationsController), nameof(V4NotificationsController.SetExternalSender) },

        // Closed for the read as well: it names the apps the demo's owner connected.
        { typeof(V4NotificationsController), nameof(V4NotificationsController.GetExternalSenders) },

        // Sign-in factors on the shared subject. Enrolling binds a visitor's own authenticator to
        // the account every other visitor uses; listing shows them each other's credential labels;
        // revoking and regenerating destroy factors and recovery codes they did not create.
        { typeof(PasskeyController), nameof(PasskeyController.RegisterOptions) },
        { typeof(PasskeyController), nameof(PasskeyController.RegisterComplete) },
        { typeof(PasskeyController), nameof(PasskeyController.ListCredentials) },
        { typeof(PasskeyController), nameof(PasskeyController.RemoveCredential) },
        { typeof(PasskeyController), nameof(PasskeyController.RegenerateRecoveryCodes) },
        { typeof(PasskeyController), nameof(PasskeyController.GetRecoveryStatus) },
        { typeof(TotpController), nameof(TotpController.Setup) },
        { typeof(TotpController), nameof(TotpController.VerifySetup) },
        { typeof(TotpController), nameof(TotpController.ListCredentials) },
        { typeof(TotpController), nameof(TotpController.RemoveCredential) },

        // Stepping down strips the shared subject's own roles, for every later visitor.
        { typeof(MemberInviteController), nameof(MemberInviteController.StepDown) },

        // The avatar every later visitor is shown. The read stays open — it is the demo account's
        // own picture, and the tiles render it.
        { typeof(AvatarController), nameof(AvatarController.Upload) },
        { typeof(AvatarController), nameof(AvatarController.Delete) },
    };

    [Theory]
    [MemberData(nameof(GatedEndpoints))]
    public void Endpoint_RefusesTheSharedDemoSubject(Type controller, string action)
    {
        var method = controller.GetMethod(action, BindingFlags.Public | BindingFlags.Instance);
        method.Should().NotBeNull(
            "{0}.{1} is pinned by this test; renaming it without moving the gate would " +
            "otherwise drop the gate silently",
            controller.Name, action);

        ControllerActionReflection.DeniesTheDemoSubject(method!, controller).Should().BeTrue(
            "{0}.{1} is reachable with a demo session, which any anonymous caller can " +
            "obtain, and it either acts as a platform user or writes state onto the shared " +
            "subject that later visitors can read",
            controller.Name, action);
    }

    /// <summary>
    /// Positive control: proves the assertion discriminates rather than passing because the
    /// attribute lookup always succeeds.
    /// </summary>
    [Fact]
    public void TheGuardDetectsAnUngatedEndpoint()
    {
        var ungated = typeof(GuestLinkController)
            .GetMethod(nameof(GuestLinkController.ActivateGuestLink), BindingFlags.Public | BindingFlags.Instance);

        ungated.Should().NotBeNull();
        ungated!.GetCustomAttribute<DenyDemoSubjectAttribute>().Should().BeNull();
        typeof(GuestLinkController).GetCustomAttribute<DenyDemoSubjectAttribute>().Should().BeNull(
            "the gate is per-endpoint here, so the guest-activation path stays open");
    }

    /// <summary>
    /// Listing sessions stays open while revoking them does not: the rows carry no address — the
    /// repository scrubs them for a demo subject — and no device beyond <c>demo-visitor</c>, so the
    /// list tells a visitor only how many people are on the demo.
    /// </summary>
    [Fact]
    public void TheSessionListStaysOpenWhileRevocationDoesNot()
    {
        var list = typeof(SessionsController)
            .GetMethod(nameof(SessionsController.List), BindingFlags.Public | BindingFlags.Instance);

        list.Should().NotBeNull();
        list!.GetCustomAttribute<DenyDemoSubjectAttribute>().Should().BeNull();
        typeof(SessionsController).GetCustomAttribute<DenyDemoSubjectAttribute>().Should().BeNull(
            "gating the controller would take the list with it");
    }
}
