using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// Guards write-scope enforcement on the V4 plane. The V4 controllers carry only a class-level
/// <c>[Authorize]</c>, which read-only credentials satisfy — a guest link is issued read scopes
/// only (<c>GuestLinkService</c>) but is an authenticated session, and neither the share RLS policy
/// (<c>FOR SELECT</c>) nor the tenant policy's <c>WITH CHECK</c> blocks a write. Enforcement is
/// therefore <see cref="RequireDeclaredWriteScopeAttribute"/> reading the scope each controller
/// declares through <see cref="IWriteScopedController.WriteScope"/>, or an explicit
/// <see cref="RequireScopeAttribute"/> where a controller's writes span two data categories.
/// </summary>
/// <remarks>
/// <para>
/// The guard sweeps every <see cref="ControllerBase"/> subclass under
/// <c>Nocturne.API.Controllers.V4</c> by namespace rather than from a list of types, so a new
/// non-base V4 controller is under it the moment it exists. A write action there must carry a gate,
/// or be named in <see cref="GateExemptControllers"/> / <see cref="GateExemptWriteActions"/> with
/// the mechanism that governs it instead — and where that mechanism is an attribute or a namespace,
/// <see cref="EveryExemptionClaimingAnAttribute_ActuallyCarriesIt"/> asserts it is really there.
/// </para>
/// <para>
/// The V1/V2/V3 counterpart lives in <see cref="WriteEndpointScopeEnforcementTests"/>.
/// </para>
/// </remarks>
public class V4WriteScopeGatingTests
{
    private static readonly string[] WriteVerbs = ["POST", "PUT", "PATCH", "DELETE"];

    /// <summary>
    /// Every read scope in the taxonomy. Used to assert that no write action can be executed with
    /// read-only credentials (the guest-link, follower and public-share grant shape).
    /// </summary>
    private static readonly string[] AllReadScopes =
        Scope.AllScopes.Where(s => s.EndsWith(".read", StringComparison.Ordinal)).ToArray();

    /// <summary>The namespace the guard sweeps. Every controller under it is in scope.</summary>
    private const string V4Namespace = "Nocturne.API.Controllers.V4";

    /// <summary>
    /// Why a controller's write actions are not gated on a data-category scope. The category, not
    /// free prose, so the same decision cannot be restated three ways for three controllers.
    /// </summary>
    private static class NotDataCategory
    {
        /// <summary>
        /// Superuser-only surface; [RequireSuperuser] on the class or on every write action.
        /// </summary>
        public const string SuperuserAttribute = "superuser attribute, not a data scope";

        /// <summary>Registered only when the API runs in Development.</summary>
        public const string DevelopmentOnly = "dev-only controller, absent outside Development";

        /// <summary>First-run tenant creation, before any tenant or credential exists.</summary>
        public const string Setup = "pre-tenant setup, no credential to scope";

        /// <summary>
        /// Writes membership, invite, session, role, share or linked-account state — the caller's own
        /// identity and delegation graph, not patient records. Governed by the RBAC permission atoms
        /// (members.manage, roles.manage, sharing.manage), which are a separate vocabulary from the
        /// data-category scopes and are not reachable through SatisfiesScope.
        /// </summary>
        public const string IdentityAndDelegation = "identity/delegation state, governed by RBAC atoms";

        /// <summary>
        /// The push tokens a connected app keeps for itself, held to its person and its grant in every query. They are no
        /// record, and an app that only reads glucose needs them, so <c>glucose.read</c> and [RequireConnectedApp] admit it. Turning a Live
        /// Activity off needs no scope.
        /// </summary>
        public const string OwnPushToken = "the app's own push token, held to its person and grant";

        /// <summary>
        /// A team: no tenant's data, and no data-category scope names it. Refused to every credential
        /// but the person's own sign-in by [RequireInteractiveSession], and each write finds the team
        /// only through the caller's own membership of it.
        /// </summary>
        public const string OwnTeams = "teams the caller is in, only from the person's own sign-in";

        /// <summary>
        /// Tenant administration, gated on <see cref="Scope.TenantSettings"/>. An administration
        /// atom, absent from <see cref="Scope.AllScopes"/>, so no data-category scope names it.
        /// Asserted per controller by
        /// <see cref="EveryExemptionClaimingAnAttribute_ActuallyCarriesIt"/>, and behaviourally for
        /// the connector settings controllers by <see cref="ConnectorConfigurationScopeTests"/>.
        /// </summary>
        public const string TenantSettingsScope = "tenant administration, gated on tenant.settings";

        /// <summary>
        /// Who may sign in to CareLink, decided in the handler because no attribute can express it: a
        /// session needs only connectors.readwrite, another credential tenant.settings, and the desktop
        /// link token holds a scope outside the OAuth vocabulary that resolves to an empty set.
        /// Every controller filed under this must have a test that drives the real handler, which
        /// <see cref="HandlerGuardedControllers_HaveABehaviouralTest"/> asserts.
        /// </summary>
        public const string ConnectorHandlerGuard = "connectors.readwrite of a session, or tenant.settings, enforced in the handler";

        /// <summary>
        /// POST whose handler computes and returns: a statistic over the values in the request
        /// body, a report render, or a replay over stored history for a window the body supplies.
        /// Nothing is persisted, so there is no write to scope.
        /// </summary>
        public const string ComputesAndReturns = "computes and returns, persists nothing";

        /// <summary>
        /// Per-user or per-tenant presentation or authoring state with no patient
        /// observation in it: what the caller has seen, how they want it shown, and work
        /// in progress they have not submitted anywhere.
        /// </summary>
        public const string PresentationState = "presentation state, no patient data";

        /// <summary>
        /// Deliberately <c>[AllowAnonymous]</c>. There is no credential to scope, so a scope gate
        /// cannot apply; whether the endpoint should be anonymous at all is the anonymous-endpoint
        /// audit's question, not this taxonomy's.
        /// </summary>
        public const string AnonymousByDeclaration = "anonymous endpoint, no credential to scope";

        /// <summary>
        /// Tenant-wide operational configuration: audit and analytics collection settings. Not a
        /// patient record, and the taxonomy has no scope that names it — <see cref="ShareDataCategories"/> classifies
        /// tables of observations. Needs a scope of its own before it can be gated.
        /// </summary>
        public const string TenantOperationalConfig = "tenant operational config, no scope in the taxonomy";

        /// <summary>Sends to an external service and persists no tenant row.</summary>
        public const string OutboundOnly = "outbound call, persists no tenant data";

        /// <summary>
        /// Changes only the caller's own identity, sessions, links, avatar or app grants, keyed by
        /// their subject; a row another subject holds matches nothing.
        /// </summary>
        public const string OwnIdentity = "the caller's own identity state, keyed by their subject";

        /// <summary>The row is found by a token the caller presents, so holding the token is the control.</summary>
        public const string CapabilityToken = "row found by a token the caller presents";

        /// <summary>
        /// Creates a tenant the caller will own. No scope in the tenant the request resolved to can
        /// govern it; the instance's self-service setting or the creation invite does.
        /// </summary>
        public const string CreatesOwnTenant = "creates a tenant the caller owns, no tenant scope applies";

        /// <summary>
        /// Asks to join, or narrows the caller's own membership. Refused unless the result holds no
        /// more than the caller already holds.
        /// </summary>
        public const string OwnMembership = "the caller's own membership, can only narrow or ask";

        /// <summary>
        /// Binds something to the caller's own subject, so only the person's own sign-in may do it
        /// (<c>[RequireInteractiveSession]</c>, asserted by
        /// <see cref="EveryExemptionClaimingAnAttribute_ActuallyCarriesIt"/>). No scope applies: a
        /// delegated credential holding every scope still is not the person.
        /// </summary>
        public const string OwnSignIn = "binds to the caller's own subject, from their own sign-in";

        /// <summary>
        /// A record that the caller saw a firing alarm. Gated on <c>alerts.read</c> so a share or
        /// guest link can make it; it changes no excursion, instance, mute or delivery.
        /// </summary>
        public const string AlertReceipt = "append-only receipt; changes no alert state";
    }

    /// <summary>
    /// Controllers under <see cref="V4Namespace"/> whose write actions are governed by something
    /// other than a data-category write scope. Listed per controller with the mechanism that governs
    /// it instead, because the whole controller shares one answer;
    /// <see cref="GateExemptWriteActions"/> carries the per-action exceptions. A controller absent
    /// from both must gate every write action, so a new V4 controller fails the guard until someone
    /// decides which of these it is.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> GateExemptControllers =
        new Dictionary<string, string>(V4ScopeGuardExemptions.Controllers, StringComparer.Ordinal)
        {
            ["SubjectAdminController"] = V4ScopeGuardExemptions.PlatformAdminRole,
            ["TenantCreationInviteAdminController"] = V4ScopeGuardExemptions.PlatformAdminRole,
            ["PlatformPolicyController"] = V4ScopeGuardExemptions.PlatformAdminRole,
            ["PeerAdminController"] = V4ScopeGuardExemptions.PlatformAdminRole,
            ["RelayAdminController"] = V4ScopeGuardExemptions.PlatformAdminRole,
            ["UsageReportAdminController"] = V4ScopeGuardExemptions.PlatformAdminRole,
            ["TenantNotificationsController"] = V4ScopeGuardExemptions.PlatformAdminRole,

            ["DeduplicationController"] = NotDataCategory.SuperuserAttribute,
            ["MigrationController"] = NotDataCategory.SuperuserAttribute,
            ["RejectedUploadsController"] = NotDataCategory.TenantSettingsScope,

            ["DevAdminController"] = NotDataCategory.DevelopmentOnly,
            ["DevAuthController"] = NotDataCategory.DevelopmentOnly,

            ["SetupController"] = NotDataCategory.Setup,
            ["PlatformController"] = NotDataCategory.Setup,
            ["MyTenantsController"] = NotDataCategory.Setup,
            ["TeamsController"] = NotDataCategory.OwnTeams,
            ["TenantCreationInviteController"] = NotDataCategory.Setup,

            ["AvatarController"] = NotDataCategory.IdentityAndDelegation,
            ["ChatIdentityController"] = NotDataCategory.IdentityAndDelegation,
            ["ConnectedAppsController"] = NotDataCategory.IdentityAndDelegation,
            ["GuestLinkController"] = NotDataCategory.IdentityAndDelegation,
            ["MemberInviteController"] = NotDataCategory.IdentityAndDelegation,
            ["MemberRecoveryController"] = NotDataCategory.IdentityAndDelegation,
            ["MembershipRequestController"] = NotDataCategory.IdentityAndDelegation,
            ["RoleController"] = NotDataCategory.IdentityAndDelegation,
            ["SessionsController"] = NotDataCategory.IdentityAndDelegation,
            ["ShareLinkController"] = NotDataCategory.IdentityAndDelegation,

            // Public year-in-review links, share state under sharing.manage like the share link, and
            // only from the person's own sign-in. Making one also needs reports.read and glucose read,
            // checked in the action.
            ["WrappedLinksController"] = NotDataCategory.IdentityAndDelegation,

            ["MyFitnessPalSettingsController"] = NotDataCategory.TenantSettingsScope,
            // Which temporary targets and overrides Loop Analysis counts as exercise: one definition
            // for the whole tenant, applied to every member's analysis.
            ["ExerciseAdjustmentsController"] = NotDataCategory.TenantSettingsScope,
            ["WebhookSettingsController"] = NotDataCategory.TenantSettingsScope,

            ["CareLinkConnectController"] = NotDataCategory.ConnectorHandlerGuard,

            ["DebugController"] = NotDataCategory.ComputesAndReturns,
            ["StatisticsController"] = NotDataCategory.ComputesAndReturns,

            // Both replay actions compute over the STORED alert rules and glucose history — the
            // body supplies only the window — and return the events that would have fired.
            // AlertReplayService has no SaveChangesAsync and adds to no DbSet, so a POST here is a
            // read the body shape forced off GET. As a read it is gated: the class requires
            // alerts.read and AlertReplayReadScopeGuard drops the fact timelines outside the
            // caller's categories, asserted by AlertReplayReadScopeTests.
            ["AlertReplayController"] = NotDataCategory.ComputesAndReturns,

            // A saved report spec names datasets, ranges and chart bindings, no readings, and the
            // taxonomy has no reports.readwrite. Writes need reports.read and the member's own
            // sign-in ([RequireInteractiveSession]); Run computes and returns, persisting nothing.
            ["CustomReportsController"] = NotDataCategory.PresentationState,
            ["CoachMarkController"] = NotDataCategory.PresentationState,
            ["UserPreferencesController"] = NotDataCategory.PresentationState,

            ["AuditController"] = NotDataCategory.TenantOperationalConfig,
            ["TenantSettingsController"] = NotDataCategory.TenantOperationalConfig,

            // The preferred processing and the source defaults are one value for the whole tenant,
            // applied to every member's view and every upload.
            ["GlucoseProcessingSettingsController"] = NotDataCategory.TenantSettingsScope,

            ["SupportController"] = NotDataCategory.OutboundOnly,

            // The heartbeat sets the instance-wide chat-channel availability; only the web app's own
            // bot process, which presents the instance key, reports it.
            ["SystemController"] = V4ScopeGuardExemptions.InstanceKey,

            // Resolve is a POST only to keep the session token out of the URL; it reads a refresh
            // token's owner and writes nothing. Only the hosting operator, with the instance key, asks.
            ["SessionResolutionController"] = V4ScopeGuardExemptions.InstanceKey,
        };

    /// <summary>
    /// Write actions under <see cref="V4Namespace"/> that deliberately carry no scope attribute,
    /// keyed <c>Controller.Action</c> with the reason. Any other ungated write action fails the
    /// guard, so a new non-base V4 controller cannot be added without either a gate or a decision
    /// recorded here.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> GateExemptWriteActions =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // The caller's own notification bookkeeping: MarkAsRead / MarkAllAsRead set read_at,
            // DismissNotification sets the archive flags. Each is confined to a row whose UserId is
            // the caller's subject (InAppNotificationService checks it, and the mark-all repository
            // query is keyed by user), and none changes alert state — archiving an alert.firing
            // notification neither acknowledges nor silences the excursion behind it. SetBellSetting
            // writes which types the caller's own bell shows, keyed by their subject, needs the
            // member's own sign-in ([RequireInteractiveSession]), and changes no notification or
            // alert. Same category as CoachMarkController and UserPreferencesController above; the
            // rest of NotificationsController is gated on alerts.readwrite.
            ["NotificationsController.MarkAsRead"] = NotDataCategory.PresentationState,
            ["NotificationsController.MarkAllAsRead"] = NotDataCategory.PresentationState,
            ["NotificationsController.DismissNotification"] = NotDataCategory.PresentationState,
            ["NotificationsController.SetBellSetting"] = NotDataCategory.PresentationState,
            ["NotificationsController.SetExternalSender"] = NotDataCategory.PresentationState,

            // Both open a pull request on the upstream repository through the GitHub API and
            // persist no tenant row, the same shape as SupportController above. The relay route is
            // additionally [AllowAnonymous] by design: it is the ingress for instances that have no
            // PAT of their own, so there is no credential whose scopes could be checked.
            // The draft store holds the caller's own in-progress translations, keyed by their
            // subject id, and nothing else reads it. SubmitDrafts opens the same upstream PR as
            // SubmitContribution and then deletes the drafts it managed to apply.
            ["TranslationsController.UpsertDrafts"] = NotDataCategory.PresentationState,
            ["TranslationsController.ClearDrafts"] = NotDataCategory.PresentationState,
            ["TranslationsController.SubmitDrafts"] = NotDataCategory.PresentationState,

            ["TranslationsController.SubmitContribution"] = NotDataCategory.OutboundOnly,
            ["TranslationsController.AcceptRelayedContribution"] = NotDataCategory.AnonymousByDeclaration,

            // Same shape as the translation contribution routes: the content studio proposes a
            // .svx file as an upstream pull request and stores nothing locally.
            ["ContentContributionsController.SubmitContribution"] = NotDataCategory.OutboundOnly,
            ["ContentContributionsController.AcceptRelayedContribution"] = NotDataCategory.AnonymousByDeclaration,

            ["AppPushTokensController.RegisterAppPushToken"] = NotDataCategory.OwnPushToken,
            ["AppPushTokensController.UpdateAppPushToken"] = NotDataCategory.OwnPushToken,
            ["AppPushTokensController.RemoveAppPushToken"] = NotDataCategory.OwnPushToken,
            ["AppPushTokensController.TurnOffLiveActivity"] = NotDataCategory.OwnPushToken,

            ["AlertsController.MarkSeen"] = NotDataCategory.AlertReceipt,

            // The clock face is the capability, and the face's owner turned acknowledging on.
            ["ClockFaceAlertsController.MarkClockAlertSeen"] = NotDataCategory.AnonymousByDeclaration,

            // The clock face is the capability; each action is behind its own opt-in, which takes the
            // owner's direct alerts.readwrite and is served only while the owner may still give it.
            ["ClockFaceAlertsController.AcknowledgeClockAlert"] = NotDataCategory.AnonymousByDeclaration,
            ["ClockFaceAlertsController.SnoozeClockAlert"] = NotDataCategory.AnonymousByDeclaration,

            // The page-view beacon adds one to an instance-wide count of a route id and stores
            // nothing about the caller or the tenant, and pages a viewer opens before signing in
            // are counted too.
            ["PageViewController.RecordPageView"] = NotDataCategory.AnonymousByDeclaration,

            // Actions in a controller of GateExemptControllers that declare no admission. The
            // controller entry waives only the data-category mapping, so each is named here.
            ["CoachMarkController.UpdateStatus"] = NotDataCategory.PresentationState,
            ["CoachMarkController.DeleteAll"] = NotDataCategory.PresentationState,
            ["UserPreferencesController.UpdatePreferences"] = NotDataCategory.PresentationState,
            ["DebugController.PreviewEntries"] = NotDataCategory.ComputesAndReturns,
            // Reads the query's body forced off GET: the service reads each person under the caller's own
            // access to them, as the overview's GET did, and stores nothing.
            ["MyTenantsController.GetOverview"] = NotDataCategory.ComputesAndReturns,
            ["MyTenantsController.GetReview"] = NotDataCategory.ComputesAndReturns,
            ["SupportController.CreateIssue"] = NotDataCategory.OutboundOnly,

            ["RecoveryEmailController.SetRecoveryEmail"] = NotDataCategory.OwnIdentity,
            // A rule is found only on a context pinned to the caller's subject, under a strict subject_pin.
            ["FlagRulesController.CreateFlagRule"] = NotDataCategory.OwnIdentity,
            ["FlagRulesController.UpdateFlagRule"] = NotDataCategory.OwnIdentity,
            ["FlagRulesController.DeleteFlagRule"] = NotDataCategory.OwnIdentity,
            ["FlagRulesController.CreateTeamFlagRule"] = NotDataCategory.OwnTeams,
            ["FlagRulesController.UpdateTeamFlagRule"] = NotDataCategory.OwnTeams,
            ["FlagRulesController.DeleteTeamFlagRule"] = NotDataCategory.OwnTeams,
            // A view is found only on a context pinned to the caller's subject, under a strict subject_pin.
            ["PeopleViewsController.CreatePeopleView"] = NotDataCategory.OwnIdentity,
            ["PeopleViewsController.UpdatePeopleView"] = NotDataCategory.OwnIdentity,
            ["PeopleViewsController.DeletePeopleView"] = NotDataCategory.OwnIdentity,
            ["PeopleViewsController.ReorderPeopleViews"] = NotDataCategory.OwnIdentity,
            ["RecoveryEmailController.DeleteRecoveryEmail"] = NotDataCategory.OwnIdentity,
            ["AvatarController.Upload"] = NotDataCategory.OwnIdentity,
            ["AvatarController.Delete"] = NotDataCategory.OwnIdentity,
            ["ChatIdentityController.SetDefault"] = NotDataCategory.OwnIdentity,
            ["ChatIdentityController.UpdateLink"] = NotDataCategory.OwnIdentity,
            ["ChatIdentityController.RevokeLink"] = NotDataCategory.OwnIdentity,
            ["ConnectedAppsController.Revoke"] = NotDataCategory.OwnIdentity,
            ["SessionsController.Revoke"] = NotDataCategory.OwnIdentity,
            ["SessionsController.RevokeOthers"] = NotDataCategory.OwnIdentity,
            // GuestLinkService refuses a link the caller neither holds nor created.
            ["GuestLinkController.RevokeGuestLink"] = NotDataCategory.OwnIdentity,
            ["GuestLinkController.DismissGuestLink"] = NotDataCategory.OwnIdentity,

            // Links the chat account the pending token names to the caller's own subject.
            ["ChatIdentityController.ClaimLink"] = NotDataCategory.OwnSignIn,
            // Starts, then finishes, a relayed Discord sign-in that links the caller's own account,
            // or adds the bot to a server (a platform admin only, checked in the action).
            ["RelayDiscordController.AuthorizeRelayDiscord"] = NotDataCategory.OwnSignIn,
            ["RelayDiscordController.ReadRelayDiscordClaim"] = NotDataCategory.OwnSignIn,
            // [InviteTokenAuthorized]: the invite token admits an identity with no scopes at all.
            ["MemberInviteController.AcceptInvite"] = NotDataCategory.CapabilityToken,

            ["MembershipRequestController.CreateRequest"] = NotDataCategory.OwnMembership,
            // Refused unless the caller could grant the caretaker role it steps down to.
            ["MemberInviteController.StepDown"] = NotDataCategory.OwnMembership,

            ["MyTenantsController.CreateTenant"] = NotDataCategory.CreatesOwnTenant,
            ["PlatformController.CreateTenant"] = NotDataCategory.CreatesOwnTenant,
            ["TenantCreationInviteController.Redeem"] = NotDataCategory.CreatesOwnTenant,

            // Each finds the team only through the caller's own manager row, in the same query.
            ["TeamsController.CreateTeam"] = NotDataCategory.OwnTeams,
            ["TeamsController.RenameTeam"] = NotDataCategory.OwnTeams,
            ["TeamsController.RemoveManager"] = NotDataCategory.OwnTeams,
            ["TeamsController.CreateManagerInvite"] = NotDataCategory.OwnTeams,
            ["TeamsController.RevokeManagerInvite"] = NotDataCategory.OwnTeams,
            ["TeamsController.DeleteTeam"] = NotDataCategory.OwnTeams,
            ["TeamsController.CreateAccessLink"] = NotDataCategory.OwnTeams,
            ["TeamsController.RevokeAccessLink"] = NotDataCategory.OwnTeams,
            ["TeamsController.CreateStaffInvite"] = NotDataCategory.OwnTeams,
            ["TeamsController.RevokeStaffInvite"] = NotDataCategory.OwnTeams,
            ["TeamsController.UpdateStaff"] = NotDataCategory.OwnTeams,
            // A manager removes any staff member, and a staff member only their own row, which is leaving.
            ["TeamsController.RemoveStaff"] = NotDataCategory.OwnTeams,
            ["TeamsController.CreateGroup"] = NotDataCategory.OwnTeams,
            ["TeamsController.RenameGroup"] = NotDataCategory.OwnTeams,
            ["TeamsController.DeleteGroup"] = NotDataCategory.OwnTeams,
            ["TeamsController.RemoveGroupPerson"] = NotDataCategory.OwnTeams,
            ["TeamsController.AddGroupMembers"] = NotDataCategory.OwnTeams,
            ["TeamsController.RemoveGroupStaff"] = NotDataCategory.OwnTeams,
            ["TeamsController.SetStaffReach"] = NotDataCategory.OwnTeams,
            // The invite token is what admits the caller to the team.
            ["TeamsController.AcceptInvite"] = NotDataCategory.CapabilityToken,
            ["TeamsController.AcceptStaffInvite"] = NotDataCategory.CapabilityToken,
            // The link's token finds the team; the caller's own owner membership of the chosen site,
            // read by the action, is what lets them give it access.
            ["TeamsController.ApproveAccessLink"] = NotDataCategory.CapabilityToken,
        };

    /// <summary>
    /// The write scope each single-category V4 controller requires, whether it declares it through
    /// <see cref="IWriteScopedController"/> or repeats a <see cref="RequireScopeAttribute"/> per
    /// action. Derived from the data category the record's table belongs to in
    /// <see cref="ShareDataCategories"/> (the read-side classification) and from the scope the
    /// equivalent V1 endpoint requires.
    /// <see cref="EveryNonBaseV4WriteAction_HasAnExpectedScopeOrAnExemption"/> keeps it exhaustive,
    /// so a new V4 controller must be added here with a deliberate category or exempted.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ExpectedWriteScopes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // glucose: sensor_glucose / meter_glucose / calibrations / bg_checks all sit under
            // glucose.read; v1 entries create requires glucose.readwrite.
            ["SensorGlucoseController"] = Scope.GlucoseReadWrite,
            ["MeterGlucoseController"] = Scope.GlucoseReadWrite,
            ["CalibrationController"] = Scope.GlucoseReadWrite,
            ["BGCheckController"] = Scope.GlucoseReadWrite,

            // glucose: manually-entered lab HbA1c results are compared against the glucose-derived
            // eHbA1c estimate; not part of the V4 sync/dedup family, but the same category as the
            // other glucose observation tables above.
            ["LabHbA1cController"] = Scope.GlucoseReadWrite,

            // glucose: accepting a compression-low suggestion writes a DataExclusion state span,
            // which decides whether the flagged readings count towards analytics and reports —
            // the category StateSpanWriteScopeGuard maps to glucose.readwrite. Dismiss, delete and
            // detection write the compression_low_suggestions rows that propose one.
            ["CompressionLowController"] = Scope.GlucoseReadWrite,

            // glucose: a person's mark is a DataExclusion state span, the same category as an
            // accepted compression low above. The controller's reads take the analytics scopes.
            ["ErroneousReadingsController"] = Scope.GlucoseReadWrite,

            // treatments: boluses / basal_injections / bolus_calculations sit under treatments.read;
            // notes are the V4 form of a legacy text treatment. v1 treatments create requires
            // treatments.readwrite.
            ["BolusController"] = Scope.TreatmentsReadWrite,
            ["BasalInjectionController"] = Scope.TreatmentsReadWrite,
            ["BolusCalculationController"] = Scope.TreatmentsReadWrite,
            ["NoteController"] = Scope.TreatmentsReadWrite,

            // devices: device_events sits under devices.read, matching the sibling snapshot
            // controllers (ApsSnapshotController's bulk write requires devices.readwrite).
            ["DeviceEventController"] = Scope.DevicesReadWrite,

            // devices: a site placement says where the hardware of a device event went.
            ["SitePlacementController"] = Scope.DevicesReadWrite,

            // devices: system_events are the alarms, warnings and notices a pump or sensor raised,
            // read under devices.read like the device events beside them.
            ["SystemEventsController"] = Scope.DevicesReadWrite,

            // therapy: therapy_settings and the basal / carb ratio / sensitivity / target range
            // schedules are the therapy category (therapy.read on the read side); v1 and v3 profile
            // writes require therapy.readwrite.
            ["ProfileController"] = Scope.TherapyReadWrite,
            ["SetupTherapyController"] = Scope.TherapyReadWrite,

            // therapy: an activation runs a stored profile, so recording, ending and deleting a
            // person's profile switch takes therapy.readwrite, as writing the profile does.
            ["ProfileActivationsController"] = Scope.TherapyReadWrite,

            // therapy: a remote-control registration is served on the profile, which v1 uploaders
            // write with therapy.readwrite.
            ["RemoteControlRegistrationsController"] = Scope.TherapyReadWrite,

            // treatments: carb_intakes sits under treatments.read, POST /meals also writes a bolus,
            // and treatment_foods is keyed by carb intake (the food catalog is only read).
            ["CarbIntakeController"] = Scope.TreatmentsReadWrite,
            ["NutritionController"] = Scope.TreatmentsReadWrite,

            // food: foods sits under food.read and user_food_favorites is the same category;
            // v1 and v3 food writes require food.readwrite.
            ["FoodsController"] = Scope.FoodReadWrite,

            // food: connector_food_entries are the raw nutrition records a food app logged, which
            // meal matching turns into suggested carb intakes.
            ["ConnectorFoodEntriesController"] = Scope.FoodReadWrite,

            // therapy: body_weights has no category scope of its own. The record is patient clinical
            // configuration written from the Patient Record settings form alongside therapy settings.
            ["BodyWeightController"] = Scope.TherapyReadWrite,

            // goals: goals and goal_events have a write scope of their own, which every write needs
            // alone. The reads need reports.read, since a goal is judged with the reports engine.
            ["GoalsController"] = Scope.GoalsWrite,
            ["GoogleHealthController"] = Scope.TenantSettings,

            // connectors: a connector's configuration and secrets. ConnectorConfigurationScopeTests
            // pins who keeps it.
            ["ConfigurationController"] = Scope.ConnectorsReadWrite,
            ["ConnectorStatusController"] = Scope.ConnectorsReadWrite,
            ["OuraController"] = Scope.TenantSettings,
            ["GlookoModeController"] = Scope.TenantSettings,

            // treatments: state_spans is the decomposed form of the legacy treatment events
            // (temporary target, profile switch, exercise, illness, travel) and of the temp-basal
            // spans V3 TreatmentsController writes. v1 activity writes require treatments.readwrite.

            // therapy: the timezone timeline is the same patient clinical configuration as the
            // timezone on patient_records, which PatientRecordController gates on therapy.readwrite.
            ["TimezoneTimelineController"] = Scope.TherapyReadWrite,

            // alerts: the tracker_* tables are monitoring state, not patient observations — a
            // definition's thresholds become managed alert rules and acking an instance acks an
            // alert excursion. v1/v2 notification writes require alerts.readwrite.
            ["TrackersController"] = Scope.AlertsReadWrite,
            ["TrackerLegacyFallbacksController"] = Scope.AlertsReadWrite,

            // alerts: UISettingsConfiguration is tenant-wide and carries NotificationSettings, the
            // alarm thresholds and profiles that decide whether a low-glucose alert fires.
            ["UISettingsController"] = Scope.AlertsReadWrite,

            // alerts: the rest of the alert surface. A rule and its channels decide whether an
            // alert reaches anyone; acknowledging, snoozing and recording a delivery outcome close
            // or silence an excursion; a DND window and the tenant-wide manual toggle suppress
            // delivery outright; a custom sound is what an alert plays; an invite attaches a
            // follower to a rule channel; an in-app notification is a delivery channel. v1/v2
            // notification writes require alerts.readwrite.
            ["AlertRulesController"] = Scope.AlertsReadWrite,
            ["AlertsController"] = Scope.AlertsReadWrite,
            ["DndWindowsController"] = Scope.AlertsReadWrite,
            ["TenantAlertSettingsController"] = Scope.AlertsReadWrite,
            ["AlertCustomSoundsController"] = Scope.AlertsReadWrite,
            ["AlertInvitesController"] = Scope.AlertsReadWrite,
            ["NotificationsController"] = Scope.AlertsReadWrite,

            // devices: a reservoir report is stored as a manual-source pump_snapshots row, and a fill
            // additionally writes a device_events row. Both are the devices category.
            ["ReservoirReportsController"] = Scope.DevicesReadWrite,

            // Controllers that gate with a per-action [RequireScope] rather than a declaration. Their
            // categories are their own dedicated tables.
            ["SleepController"] = Scope.SleepReadWrite,
            ["HeartRateController"] = Scope.HeartRateReadWrite,
            ["FluidIntakeController"] = Scope.FoodReadWrite,
            ["StepCountController"] = Scope.StepCountReadWrite,
            ["TempBasalController"] = Scope.TreatmentsReadWrite,

            // client_devices is the member's own registered notification targets, not patient data.
            // The actions accept either member-personal capability scope; device.notify is the one
            // asserted, and neither is satisfiable by a read-only credential.
            ["ClientDevicesController"] = Scope.DeviceNotify,

            // setup_hub_items and the tenant's strip dismissal are the owner's onboarding state, not
            // a data category; the hub is owner-only like the onboarding answers it follows on from.
            ["SetupHubController"] = Scope.FullAccess,

            // The setup hub's Alerts and Devices items write the tables the alert, patient-record and
            // tracker controllers gate on their categories, and each action names that category, but
            // setup is the owner's, so each also requires full access.
            ["SetupAlertsController"] = Scope.FullAccess,
            ["SetupDevicesController"] = Scope.FullAccess,

            // See the ClockFacesController remarks.
            ["ClockFacesController"] = Scope.SharingManage,

            // Its POSTs write nothing: they preview the values and the chart of a layout the editor
            // has not saved, under the same scope as saving one.
            ["ClockFaceDataController"] = Scope.SharingManage,
        };

    /// <summary>
    /// Per-action expectations for controllers whose writes span two data categories, so a single
    /// declared scope would either over- or under-gate. Asserted exhaustively against the
    /// controller's write actions.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ExpectedActionScopes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // patient_records carries the clinical configuration (diabetes type, timezone) the
            // profile and bolus maths read; patient_insulins carries DIA / peak / curve, the inputs
            // to the IOB calculation. Both are therapy settings.
            ["PatientRecordController.UpdatePatientRecord"] = Scope.TherapyReadWrite,
            ["PatientRecordController.SetCarbAbsorptionRate"] = Scope.TherapyReadWrite,
            ["PatientRecordController.SetTargetGroup"] = Scope.TherapyReadWrite,
            ["PatientRecordController.CreateInsulin"] = Scope.TherapyReadWrite,
            ["PatientRecordController.UpdateInsulin"] = Scope.TherapyReadWrite,
            ["PatientRecordController.DeleteInsulin"] = Scope.TherapyReadWrite,

            // patient_devices is the device registry (and CreateDevice/UpdateDevice resolve a row in
            // the `devices` master table), matching devices.readwrite on the v1/v3 device endpoints.
            ["PatientRecordController.CreateDevice"] = Scope.DevicesReadWrite,
            ["PatientRecordController.UpdateDevice"] = Scope.DevicesReadWrite,
            ["PatientRecordController.DeleteDevice"] = Scope.DevicesReadWrite,
            ["PatientRecordController.ReorderDevices"] = Scope.DevicesReadWrite,
            ["PatientRecordController.SetPrimaryCgm"] = Scope.DevicesReadWrite,
            ["PatientRecordController.ClearPrimaryCgm"] = Scope.DevicesReadWrite,

            // One choice for the whole tenant.
            ["SiteRotationController.SaveSiteRotationSettings"] = Scope.TenantSettings,

            // Accepting a match writes a treatment_foods row keyed by the carb intake — a COB input,
            // the same table NutritionController gates on treatments.readwrite. Dismissing writes
            // only the connector_food_entries status, which is the food category.
            ["MealMatchingController.AcceptMatch"] = Scope.TreatmentsReadWrite,
            ["MealMatchingController.DismissMatch"] = Scope.FoodReadWrite,

            // A connected app's notices for members' trays: no data category, a capability scope
            // of their own. The handler also refuses any credential but an app's access token.
            ["ExternalNotificationsController.Send"] = Scope.NotificationsSend,
            ["ExternalNotificationsController.Withdraw"] = Scope.NotificationsSend,

            // Setup is the owner's: entering or confirming therapy settings takes full access as
            // well as the therapy.readwrite the controller declares.
            ["SetupTherapyController.ConfirmTherapySettings"] = Scope.FullAccess,
            ["SetupTherapyController.EnterTherapySettings"] = Scope.FullAccess,

            // The baseline admitting an activity write, underneath the per-record
            // ActivityWriteScopeGuard that gates the record's own category. Create and update also
            // admit sleep.readwrite; the rationale is on ActivityController itself.
            ["ActivityController.CreateActivities"] = Scope.TreatmentsReadWrite,
            ["ActivityController.UpdateActivity"] = Scope.TreatmentsReadWrite,
            ["ActivityController.DeleteActivity"] = Scope.TreatmentsReadWrite,

            // Deleting imported records removes health data across categories, which is tenant
            // administration. Triggering a sync or re-pull only drives a connector. The behavioural
            // half is ServicesControllerScopeTests.
            ["ServicesController.DeleteDemoData"] = Scope.TenantSettings,
            ["ServicesController.DeleteDataSourceData"] = Scope.TenantSettings,
            ["ServicesController.DeleteConnectionRecords"] = Scope.TenantSettings,
            ["ServicesController.DeleteConnectorData"] = Scope.TenantSettings,
            ["ServicesController.TriggerConnectorSync"] = Scope.ConnectorsReadWrite,
            ["ServicesController.ResetConnectorCursor"] = Scope.ConnectorsReadWrite,
        };

    [Fact]
    public void ReadOnlyGuestLinkScopes_CannotWriteGlucose()
    {
        // The maximum a guest link can hold: GuestLinkService.AllowedGuestScopes is read-only.
        var guestScopes = Scope.Normalize([Scope.HealthRead, Scope.TherapyRead, Scope.ReportsRead, Scope.AlertsRead]);

        var result = Evaluate(NewSensorGlucoseController(), authenticated: true, guestScopes.ToArray());

        result.Should().BeOfType<ScopeForbiddenResult>(
            "a read-only guest session must not be able to create, update, or delete a glucose reading");
    }

    [Fact]
    public void ReadScopedCredential_CannotWriteTreatments()
    {
        var result = Evaluate(NewBolusController(), authenticated: true, Scope.TreatmentsRead, Scope.GlucoseRead);

        result.Should().BeOfType<ScopeForbiddenResult>();
    }

    [Fact]
    public void ReadWriteScopedCredential_CanWrite()
    {
        Evaluate(NewBolusController(), authenticated: true, Scope.TreatmentsReadWrite)
            .Should().BeNull();
        Evaluate(NewSensorGlucoseController(), authenticated: true, Scope.GlucoseReadWrite)
            .Should().BeNull();
    }

    [Fact]
    public void ReadWriteScopeForAnotherCategory_DoesNotUnlockWrites()
    {
        Evaluate(NewBolusController(), authenticated: true, Scope.GlucoseReadWrite)
            .Should().BeOfType<ScopeForbiddenResult>();
    }

    [Fact]
    public void FullAccessGrant_CanWrite()
    {
        // A legacy api-secret normalises to "*" — the uploaders that authenticate that way
        // (AAPS/Loop/Trio/xDrip+) must keep writing.
        Evaluate(NewSensorGlucoseController(), authenticated: true, Scope.FullAccess)
            .Should().BeNull();
    }

    [Fact]
    public void UnauthenticatedRequest_IsRejectedWith401()
    {
        Evaluate(NewSensorGlucoseController(), authenticated: false, Scope.GlucoseReadWrite)
            .Should().BeOfType<UnauthorizedResult>();
    }

    [Fact]
    public void ControllerDeclaringNoWriteScope_IsDenied()
    {
        // Fail closed: the filter denies rather than admits when there is no declaration to check,
        // including on a controller that does not implement IWriteScopedController at all.
        Evaluate(new UndeclaredController(), authenticated: true, Scope.FullAccess)
            .Should().BeOfType<ForbidResult>();
        Evaluate(new EmptyScopeController(), authenticated: true, Scope.FullAccess)
            .Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public void EveryWriteScopedController_DeclaresItsExpectedWriteScope()
    {
        var controllers = WriteScopedControllers().ToList();

        controllers.Select(t => t.Name).Should().BeSubsetOf(ExpectedWriteScopes.Keys,
            "every write-scoped V4 controller must be mapped to a data category in ExpectedWriteScopes");

        foreach (var controller in controllers)
        {
            var declared = ((IWriteScopedController)ScopeDeclarationInstance(controller)).WriteScope;

            declared.Should().Be(ExpectedWriteScopes[controller.Name],
                $"{controller.Name} must gate its writes on its own data category");
            Scope.Satisfies(AllReadScopes, declared)
                .Should().BeFalse($"{controller.Name}'s write scope must not be satisfiable by read-only scopes");

            // A declared scope that is not in the taxonomy, or that no seed role can hold, silently
            // makes the controller owner-only: SatisfiesScope short-circuits on "*", so an owner
            // never notices. sharing.readwrite is the live example — a real constant that survives
            // Normalize but that no role maps to.
            Scope.AllScopes.Should().Contain(declared,
                $"{controller.Name} declares '{declared}', which is not a scope in the taxonomy");

            RoleSeeds.Permissions
                .Where(role => role.Key != RoleSeeds.Owner)
                .Should().Contain(
                    role => Scope.Satisfies(
                        Scope.NormalizeMemberPermissions(role.Value), declared),
                    $"{controller.Name}'s write scope '{declared}' must be reachable by at least one "
                    + "non-owner seed role, or the controller is owner-only by accident");
        }
    }

    [Fact]
    public void MixedCategoryControllers_MapEveryWriteActionToItsCategory()
    {
        // A controller that writes two categories has per-action expectations, and they must stay
        // exhaustive: a new write action there has to name the category it mutates. The controllers
        // are derived from the map's own keys rather than listed, so adding one is a single edit.
        var mixedCategory = ExpectedActionScopes.Keys
            .Select(key => key.Split('.', 2)[0])
            .ToHashSet(StringComparer.Ordinal);

        var actions = V4Controllers()
            .Where(c => mixedCategory.Contains(c.Name))
            .SelectMany(c => WriteActions(c).Select(a => $"{c.Name}.{a.Name}"));

        actions.Should().BeEquivalentTo(ExpectedActionScopes.Keys,
            "every write action on a mixed-category controller must be mapped in ExpectedActionScopes");
    }

    [Fact]
    public void EveryV4WriteAction_IsScopeGated()
    {
        var violations = new List<string>();
        var readSatisfiable = new List<string>();
        var writeActionsChecked = 0;

        foreach (var controller in V4Controllers())
        {
            foreach (var action in WriteActions(controller))
            {
                writeActionsChecked++;

                if (GateExemptWriteActions.ContainsKey($"{controller.Name}.{action.Name}"))
                    continue;

                // A controller-level exemption waives the data-category mapping, not the admission.
                if (GateExemptControllers.ContainsKey(controller.Name))
                {
                    if (!ControllerActionReflection.DeclaresAdmission(action, controller))
                        violations.Add($"{controller.Name}.{action.Name} [{string.Join(",", HttpVerbs(action))}]");
                    continue;
                }

                var attributes = AppliedAttributes(controller, action);
                var gated = attributes.Any(a => a is RequireDeclaredWriteScopeAttribute
                                                     or RequireScopeAttribute
                                                     or RequirePermissionAttribute
                                                     or ScopeDecidedByAttribute);

                if (!gated)
                {
                    var verbs = HttpVerbs(action);
                    violations.Add($"{controller.Name}.{action.Name} [{string.Join(",", verbs)}]");
                    continue;
                }

                // A gate naming a read scope would admit read-only credentials, which the presence
                // check alone cannot catch.
                foreach (var required in RequiredScopes(controller, action))
                {
                    if (Scope.Satisfies(AllReadScopes, required))
                        readSatisfiable.Add($"{controller.Name}.{action.Name} requires '{required}'");
                }
            }
        }

        // Sanity: the scan must find the write surface, or the assertions below pass vacuously. The
        // floor tracks the namespace sweep (301 write actions when it was widened), so a sweep that
        // silently narrows back to a subset fails here rather than passing on the remainder.
        writeActionsChecked.Should().BeGreaterThan(280,
            "the reflection scan should discover every write endpoint under " + V4Namespace);

        violations.Should().BeEmpty(
            "every write action under " + V4Namespace + " must carry [RequireDeclaredWriteScope] "
            + "(base CRUD actions and their overrides), a [RequireScope] on it or its controller, a "
            + "[ScopeDecidedBy] naming the guard that decides it, or an entry in "
            + "GateExemptWriteActions stating why. In a controller listed in GateExemptControllers "
            + "any admission ControllerActionReflection.DeclaresAdmission recognises will do. "
            + "Unprotected: " + string.Join("; ", violations));

        readSatisfiable.Should().BeEmpty(
            "a write action must require a readwrite (or full-access) scope: " + string.Join("; ", readSatisfiable));
    }

    [Fact]
    public void EveryGateExemption_NamesALiveWriteAction()
    {
        // An exemption left behind after its action was gated, renamed, or deleted would silently
        // excuse a future action that reuses the name.
        var controllers = V4Controllers().ToList();

        var writeActions = controllers
            .SelectMany(c => WriteActions(c).Select(a => $"{c.Name}.{a.Name}"))
            .ToHashSet(StringComparer.Ordinal);
        GateExemptWriteActions.Keys.Should().BeSubsetOf(writeActions);

        var controllersWithWrites = controllers
            .Where(c => WriteActions(c).Any())
            .Select(c => c.Name)
            .ToHashSet(StringComparer.Ordinal);
        GateExemptControllers.Keys.Should().BeSubsetOf(controllersWithWrites);

        var declaredInExemptControllers = controllers
            .Where(c => GateExemptControllers.ContainsKey(c.Name))
            .SelectMany(c => WriteActions(c)
                .Where(a => ControllerActionReflection.DeclaresAdmission(a, c))
                .Select(a => $"{c.Name}.{a.Name}"))
            .Intersect(GateExemptWriteActions.Keys)
            .ToList();
        declaredInExemptControllers.Should().BeEmpty(
            "an entry for an action in an exempt controller excuses only a missing admission, so one "
            + "whose action now declares it is stale");
    }

    /// <summary>
    /// A per-record gate is a method call in the handler, so deleting the call leaves every
    /// attribute sweep here green. Each action whose scope a write guard decides
    /// (<see cref="ScopeDecidedByAttribute"/>) must therefore be covered by a test that drives the
    /// real handler. The requirement holds whether or not the action also carries a baseline scope
    /// attribute: a baseline narrows what a caller can reach, it does not substitute for the
    /// record's own category. The coverage side stays listed, so marking a new action without a
    /// behavioural test fails.
    /// </summary>
    [Fact]
    public void PerRecordGuardedActions_HaveABehaviouralTest()
    {
        var covered = new[]
        {
            // StateSpanWriteScopeTests drives all five through the real handler.
            "StateSpansController.CreateStateSpan",
            "StateSpansController.UpdateStateSpan",
            "StateSpansController.DeleteStateSpan",
            "StateSpansController.RestoreStateSpan",
            "StateSpansController.BulkRestoreStateSpans",
            // ActivityControllerV4Tests drives all three through the real handler.
            "ActivityController.CreateActivities",
            "ActivityController.UpdateActivity",
            "ActivityController.DeleteActivity",
        };

        var guarded = V4Controllers()
            .SelectMany(c => WriteActions(c)
                .Where(a => a.GetCustomAttributes<ScopeDecidedByAttribute>()
                    .Any(d => d.Type.Name.EndsWith("WriteScopeGuard", StringComparison.Ordinal)))
                .Select(a => $"{c.Name}.{a.Name}"))
            .ToList();

        guarded.Should().NotBeEmpty(
            "the scan must find the actions a write guard decides, or this test passes vacuously");

        guarded.Should().BeEquivalentTo(covered,
            "every per-record-guarded action needs a test that drives its handler");
    }

    /// <summary>
    /// An attribute-routed action with no verb constraint answers EVERY verb, so it accepts POST
    /// while carrying no <c>HttpPost</c> for the write sweep to find. There are none today; this
    /// keeps it that way rather than leaving a silent hole in the sweep's selector.
    /// </summary>
    [Fact]
    public void EveryV4Action_ConstrainsItsVerb()
    {
        var unconstrained = V4Controllers()
            .SelectMany(c => ActionCandidates(c).Select(a => (Controller: c, Action: a)))
            .Where(x => x.Action.GetCustomAttributes(inherit: true).OfType<IRouteTemplateProvider>().Any()
                        || x.Action.GetCustomAttributes(inherit: true).OfType<IActionHttpMethodProvider>().Any())
            .Where(x => HttpVerbs(x.Action).Count == 0)
            .Select(x => $"{x.Controller.Name}.{x.Action.Name}")
            .ToList();

        unconstrained.Should().BeEmpty(
            "an action with no verb constraint answers POST too, so the write sweep would miss it");
    }

    /// <summary>
    /// The sweep selects by namespace, so a controller routed under <c>api/v4</c> from a different
    /// namespace would be invisible to it. Assert the two agree rather than relying on convention.
    /// </summary>
    [Fact]
    public void EveryControllerRoutedUnderApiV4_IsInTheV4Namespace()
    {
        var strays = ApiAssembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ControllerBase).IsAssignableFrom(t))
            .Where(t => !IsUnderV4Namespace(t))
            .Where(t => t.GetCustomAttributes<RouteAttribute>(inherit: true)
                .Any(r => r.Template.StartsWith("api/v4", StringComparison.OrdinalIgnoreCase)))
            .Select(t => $"{t.Namespace}.{t.Name}")
            .ToList();

        strays.Should().BeEmpty(
            "a controller routed under api/v4 outside the V4 namespace escapes the write-scope sweep");
    }

    [Fact]
    public void EveryExemptionClaimingAnAttribute_ActuallyCarriesIt()
    {
        // The reason a controller is exempt has to stay true. Where the mechanism is an attribute or
        // a namespace, assert it rather than trusting the prose: a controller that loses its
        // [Authorize(Roles = "platform_admin")] must fail here, not sit exempt on a stale claim.
        var broken = new List<string>();

        foreach (var (name, reason) in GateExemptControllers)
        {
            var controller = V4Controllers().Single(t => t.Name == name);
            var attributes = controller.GetCustomAttributes(inherit: true);

            var holds = reason switch
            {
                _ when V4ScopeGuardExemptions.Controllers.ContainsKey(name) =>
                    V4ScopeGuardExemptions.Carries(attributes, reason),
                NotDataCategory.SuperuserAttribute => CarriesAttribute(controller, "RequireSuperuserAttribute"),
                NotDataCategory.TenantSettingsScope => GovernsEveryWrite(controller,
                    a => a is RequireScopeAttribute scope
                         && scope.Scopes.Contains(Scope.TenantSettings, StringComparer.Ordinal)),
                NotDataCategory.DevelopmentOnly => controller.Namespace == V4Namespace + ".DevOnly",
                V4ScopeGuardExemptions.InstanceKey => CarriesAttribute(controller, nameof(RequireInstanceKeyAuthAttribute)),
                _ => true,
            };

            if (!holds)
                broken.Add($"{name} claims '{reason}' but does not carry it");
        }

        foreach (var (key, reason) in GateExemptWriteActions.Where(e => e.Value == NotDataCategory.OwnSignIn))
        {
            var parts = key.Split('.', 2);
            var controller = V4Controllers().Single(t => t.Name == parts[0]);
            var action = WriteActions(controller).Single(a => a.Name == parts[1]);
            if (!AppliedAttributes(controller, action).OfType<RequireInteractiveSessionAttribute>().Any())
                broken.Add($"{key} claims '{reason}' but does not carry [RequireInteractiveSession]");
        }

        broken.Should().BeEmpty(string.Join("; ", broken));
    }

    /// <summary>
    /// Whether the named attribute governs every write action on the controller — present on the
    /// class, or repeated on each write action.
    /// </summary>
    private static bool CarriesAttribute(Type controller, string attributeTypeName) =>
        GovernsEveryWrite(controller, a => a.GetType().Name == attributeTypeName);

    /// <summary>
    /// Whether an attribute matching <paramref name="predicate"/> governs every write action on the
    /// controller — present on the class, or repeated on each write action.
    /// </summary>
    private static bool GovernsEveryWrite(Type controller, Func<object, bool> predicate) =>
        controller.GetCustomAttributes(inherit: true).Any(predicate)
        || WriteActions(controller).All(a => a.GetCustomAttributes(inherit: true).Any(predicate));

    /// <summary>
    /// <see cref="NotDataCategory.ConnectorHandlerGuard"/> is a method call in the handler, which no
    /// attribute scan can see — delete the call and the sweep stays green. So each controller filed
    /// under it must be covered by a test that drives the real handler. That coverage is listed here
    /// rather than discovered, so filing a controller under it without a behavioural test fails.
    /// </summary>
    [Fact]
    public void HandlerGuardedControllers_HaveABehaviouralTest()
    {
        // ConnectorConfigurationScopeTests drives every action through the real handler.
        var covered = new[] { "CareLinkConnectController" };

        GateExemptControllers
            .Where(entry => entry.Value == NotDataCategory.ConnectorHandlerGuard)
            .Select(entry => entry.Key)
            .Should().BeEquivalentTo(covered,
                "every handler-guarded connector controller needs a test that drives its handler");
    }

    /// <summary>
    /// An action whose only declaration is the guard that decides its scope, so it has no static
    /// scope to expect. <see cref="PerRecordGuardedActions_HaveABehaviouralTest"/> covers it instead.
    /// </summary>
    private static bool IsDecidedOnlyByAGuard(MethodInfo action) =>
        action.GetCustomAttributes<ScopeDecidedByAttribute>().Any()
        && !action.GetCustomAttributes(inherit: true)
            .Any(a => a is RequireScopeAttribute or RequireDeclaredWriteScopeAttribute);

    private static bool IsGateExempt(Type controller, MethodInfo action) =>
        GateExemptControllers.ContainsKey(controller.Name)
        || GateExemptWriteActions.ContainsKey($"{controller.Name}.{action.Name}");

    [Theory]
    [MemberData(nameof(NonBaseWriteActions))]
    public void NonBaseWriteAction_AdmitsItsCategoryAndDeniesReadOnlyCredentials(
        string controllerTypeName, string actionName, string expectedScope)
    {
        var controller = ApiAssembly.GetType(controllerTypeName)!;

        // The maximum a guest link holds (GuestLinkService.AllowedGuestScopes, read-only).
        var guestScopes = Scope.Normalize([Scope.HealthRead, Scope.TherapyRead, Scope.ReportsRead, Scope.AlertsRead]);

        EvaluateAction(controller, actionName, authenticated: true, guestScopes.ToArray())
            .Should().BeOfType<ScopeForbiddenResult>("a read-only session must not reach this write action");

        EvaluateAction(controller, actionName, authenticated: true, expectedScope)
            .Should().BeNull($"a credential holding {expectedScope} must keep writing here");

        EvaluateAction(controller, actionName, authenticated: true, Scope.FullAccess)
            .Should().BeNull("a tenant owner and a legacy api-secret both normalise to \"*\"");

        EvaluateAction(controller, actionName, authenticated: false, expectedScope)
            .Should().BeOfType<UnauthorizedResult>();

        var otherCategory = expectedScope == Scope.GlucoseReadWrite
            ? Scope.FoodReadWrite
            : Scope.GlucoseReadWrite;
        EvaluateAction(controller, actionName, authenticated: true, otherCategory)
            .Should().BeOfType<ScopeForbiddenResult>("another category's readwrite scope must not unlock this write");
    }

    /// <summary>
    /// Every write action on a non-base V4 controller, paired with the scope its category requires.
    /// Generated by reflection over <see cref="NonBaseV4Controllers"/> so a new controller or action
    /// is covered without editing the theory.
    /// <see cref="EveryNonBaseV4WriteAction_HasAnExpectedScopeOrAnExemption"/> keeps the mapping
    /// exhaustive, so an unmapped action fails loudly rather than dropping out of this data set.
    /// </summary>
    public static TheoryData<string, string, string> NonBaseWriteActions()
    {
        var data = new TheoryData<string, string, string>();

        foreach (var (controller, action, expected) in MappedNonBaseWriteActions())
        {
            data.Add(controller.FullName!, action.Name, expected);
        }

        return data;
    }

    [Fact]
    public void EveryNonBaseV4WriteAction_HasAnExpectedScopeOrAnExemption()
    {
        var unmapped = NonBaseV4Controllers()
            .SelectMany(c => WriteActions(c).Select(a => (Controller: c, Action: a)))
            .Where(x => !IsGateExempt(x.Controller, x.Action)
                        && !IsDecidedOnlyByAGuard(x.Action)
                        && !ExpectedActionScopes.ContainsKey($"{x.Controller.Name}.{x.Action.Name}")
                        && !ExpectedWriteScopes.ContainsKey(x.Controller.Name))
            .Select(x => $"{x.Controller.Name}.{x.Action.Name}")
            .ToList();

        unmapped.Should().BeEmpty(
            "every non-base V4 write action must name the data category it mutates, in "
            + "ExpectedWriteScopes (single-category controller) or ExpectedActionScopes "
            + "(mixed-category), or be exempted in GateExemptWriteActions. Unmapped: "
            + string.Join("; ", unmapped));
    }

    /// <summary>
    /// The non-base V4 write actions that have a declared scope expectation, with that scope.
    /// </summary>
    private static IEnumerable<(Type Controller, MethodInfo Action, string Expected)> MappedNonBaseWriteActions()
    {
        foreach (var controller in NonBaseV4Controllers().OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            foreach (var action in WriteActions(controller))
            {
                if (IsGateExempt(controller, action) || IsDecidedOnlyByAGuard(action))
                    continue;

                if (ExpectedActionScopes.TryGetValue($"{controller.Name}.{action.Name}", out var perAction))
                    yield return (controller, action, perAction);
                else if (ExpectedWriteScopes.TryGetValue(controller.Name, out var perController))
                    yield return (controller, action, perController);
            }
        }
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────────

    private static IActionResult? Evaluate(object controller, bool authenticated, params string[] grantedScopes)
    {
        var actionContext = new ActionContext(
            NewHttpContext(authenticated, grantedScopes), new RouteData(), new ActionDescriptor());
        var context = new ActionExecutingContext(
            actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), controller);

        new RequireDeclaredWriteScopeAttribute().OnActionExecuting(context);
        return context.Result;
    }

    private static IActionResult? EvaluateAction(
        Type controller, string actionName, bool authenticated, params string[] grantedScopes) =>
        ActionGate.Evaluate(
            controller,
            actionName,
            new HashSet<string>(grantedScopes),
            authenticated ? new AuthContext { IsAuthenticated = true, AuthType = AuthType.SessionCookie } : null);

    private static DefaultHttpContext NewHttpContext(bool authenticated, string[] grantedScopes)
    {
        var httpContext = new DefaultHttpContext();
        if (authenticated)
            httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true };
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string>(grantedScopes);
        return httpContext;
    }

    /// <summary>The attributes MVC applies to an action: its controller's, then its own.</summary>
    private static object[] AppliedAttributes(Type controller, MethodInfo action) =>
        [.. controller.GetCustomAttributes(inherit: true), .. action.GetCustomAttributes(inherit: true)];

    /// <summary>The scopes an action's gate requires: the controller's declaration, or the explicit list.</summary>
    /// <remarks>
    /// The action's own gate when it has one: a controller-wide read gate alongside it still leaves
    /// the action requiring the write scope. Without one, the controller's gate is the action's.
    /// </remarks>
    private static IEnumerable<string> RequiredScopes(Type controller, MethodInfo action)
    {
        var own = action.GetCustomAttributes(inherit: true);
        var attributes = own.Any(a => a is RequireDeclaredWriteScopeAttribute or RequireScopeAttribute)
            ? own
            : controller.GetCustomAttributes(inherit: true);

        if (attributes.Any(a => a is RequireDeclaredWriteScopeAttribute)
            && ScopeDeclarationInstance(controller) is IWriteScopedController declared)
            yield return declared.WriteScope;

        foreach (var scope in attributes.OfType<RequireScopeAttribute>().SelectMany(a => a.Scopes))
            yield return scope;
    }

    private static Assembly ApiAssembly => typeof(RequireDeclaredWriteScopeAttribute).Assembly;

    private static IEnumerable<Type> WriteScopedControllers() =>
        ApiAssembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IWriteScopedController).IsAssignableFrom(t));

    private static IEnumerable<Type> V4ControllerBaseSubclasses() =>
        ApiAssembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && DerivesFromV4Base(t));

    /// <summary>
    /// Every concrete controller under <see cref="V4Namespace"/>. Swept by namespace rather than
    /// listed, so a new V4 controller is under the guard the moment it exists.
    /// </summary>
    private static IEnumerable<Type> V4Controllers() =>
        ApiAssembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false }
                        && typeof(ControllerBase).IsAssignableFrom(t)
                        && IsUnderV4Namespace(t));

    /// <summary>
    /// The V4 controllers that cannot inherit
    /// <see cref="V4CrudControllerBase{TModel, TCreateRequest, TUpdateRequest, TRepository}"/>'s
    /// gated write actions and so carry their own gates.
    /// </summary>
    private static IEnumerable<Type> NonBaseV4Controllers() =>
        V4Controllers().Except(V4ControllerBaseSubclasses());

    private static bool IsUnderV4Namespace(Type type) =>
        type.Namespace == V4Namespace
        || type.Namespace?.StartsWith(V4Namespace + ".", StringComparison.Ordinal) == true;

    private static IEnumerable<MethodInfo> WriteActions(Type controller) =>
        controller.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(action => HttpVerbs(action).Overlaps(WriteVerbs));

    /// <summary>
    /// The verbs an action answers. Keyed off <see cref="IActionHttpMethodProvider"/> rather than
    /// <see cref="HttpMethodAttribute"/>, because <c>[AcceptVerbs]</c> implements the interface
    /// without deriving from the attribute and would otherwise be invisible to the sweep.
    /// </summary>
    private static HashSet<string> HttpVerbs(MethodInfo action) =>
        action.GetCustomAttributes(inherit: true)
            .OfType<IActionHttpMethodProvider>()
            .SelectMany(a => a.HttpMethods)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The methods MVC would treat as actions: declared on the controller itself rather than
    /// inherited from <see cref="ControllerBase"/>, not a property accessor, not <c>[NonAction]</c>.
    /// Used by <see cref="EveryV4Action_ConstrainsItsVerb"/>, since an action with no verb constraint
    /// answers every verb — including POST — and would otherwise be invisible to the write sweep.
    /// </summary>
    private static IEnumerable<MethodInfo> ActionCandidates(Type controller) =>
        controller.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => !m.IsSpecialName
                        && m.DeclaringType != typeof(ControllerBase)
                        && m.DeclaringType != typeof(object)
                        && !m.GetCustomAttributes(inherit: true).Any(a => a is NonActionAttribute));

    private static bool DerivesFromV4Base(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType
                && current.GetGenericTypeDefinition() is var definition
                && (definition == typeof(V4CrudControllerBase<,,,>) || definition == typeof(V4ReadOnlyControllerBase<,>)))
                return true;
        }

        return false;
    }

    /// <summary>
    /// A controller instance for reading <see cref="IWriteScopedController.WriteScope"/> and for
    /// running the write-scope filters. The getters return a constant, and the filters touch nothing
    /// else, so the controller is left unconstructed — several of these controllers take a
    /// <c>NocturneDbContext</c>, which has no mockable constructor.
    /// </summary>
    private static object ScopeDeclarationInstance(Type controller) =>
        RuntimeHelpers.GetUninitializedObject(controller);

    private static object NewSensorGlucoseController() =>
        ScopeDeclarationInstance(typeof(Nocturne.API.Controllers.V4.Glucose.SensorGlucoseController));

    private static object NewBolusController() =>
        ScopeDeclarationInstance(typeof(Nocturne.API.Controllers.V4.Treatments.BolusController));

    /// <summary>Stands in for a controller that never declared a write scope.</summary>
    private sealed class UndeclaredController : ControllerBase;

    /// <summary>Stands in for a controller whose declaration is present but empty.</summary>
    private sealed class EmptyScopeController : ControllerBase, IWriteScopedController
    {
        public string WriteScope => string.Empty;
    }
}
