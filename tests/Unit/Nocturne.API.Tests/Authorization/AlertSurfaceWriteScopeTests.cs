using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Nocturne.API.Authorization;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// Guards the alert surface — the controllers under
/// <c>Nocturne.API.Controllers.V4.Monitoring</c> — against a write reachable with read-only
/// credentials. Every action there that changes alert state requires
/// <see cref="Scope.AlertsReadWrite"/>, because a rule decides whether a low-glucose alert
/// reaches anyone, a DND window suppresses delivery, and an acknowledgement closes a firing
/// excursion. The exceptions are enumerated: <see cref="Ungated"/> for actions that change no alert
/// state, and <see cref="DeviceCapabilityActions"/> for the acknowledgement paths that additionally
/// accept a device capability scope.
/// </summary>
/// <remarks>
/// The namespace sweep in <see cref="V4WriteScopeGatingTests"/> covers the whole V4 plane and its
/// exemption map; this class pins the alert surface specifically, so a future Monitoring controller
/// cannot be waved through by adding it to that map, and asserts the scope resolution that decides
/// who keeps access — a seed role through <see cref="MemberScopeResolver"/>, a guest grant through
/// <see cref="Scope.ValidateGrantScopes"/>, and a client device's capability grant.
/// </remarks>
public class AlertSurfaceWriteScopeTests
{
    private const string MonitoringNamespace = "Nocturne.API.Controllers.V4.Monitoring";

    private static readonly string[] WriteVerbs = ["POST", "PUT", "PATCH", "DELETE"];

    /// <summary>
    /// The scopes the desktop Companion's OAuth grant holds (<c>DEFAULT_SCOPES</c> in
    /// <c>src/Web/packages/desktop/src-tauri/src/auth.rs</c>). Its one alert scope only reads: the
    /// companion is a read-scoped poller that additionally registers as an actuation target.
    /// </summary>
    private static readonly string[] CompanionGrantScopes =
    [
        Scope.GlucoseRead, Scope.TherapyRead, Scope.DevicesRead, Scope.AlertsRead,
        Scope.DeviceNotify, Scope.DeviceActuate,
    ];

    /// <summary>
    /// Write actions on the alert surface that deliberately carry no scope gate, or only a read
    /// gate, with the reason.
    /// Anything else fails <see cref="EveryAlertSurfaceWriteAction_RequiresAlertsReadWrite"/>.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> Ungated =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // These actions read a historical window and return the events that
            // would have fired. AlertReplayService has no SaveChangesAsync and adds to no DbSet, so
            // these are reads the request-body shape forced off GET; gating them would deny replay
            // to an alerts.read holder.
            ["AlertReplayController.Replay"] = "reads and returns; persists nothing",
            ["AlertReplayController.ReplayDryRun"] = "reads and returns; persists nothing",
            ["AlertReplayController.FindFirings"] = "reads and returns; persists nothing",

            // The caller's own notification bookkeeping — read_at, and the archive flags — on a row
            // InAppNotificationService confines to the caller's subject. Neither acknowledges nor
            // silences an excursion: archiving an alert.firing notification leaves escalation
            // running. Gating them on alerts.readwrite pinned a bell badge that a Clinician or
            // Viewer could never clear. V4WriteScopeGatingTests records the same decision under its
            // presentation-state category, alongside CoachMarkController and
            // UserPreferencesController.
            ["NotificationsController.MarkAsRead"] = "read state on the caller's own row",
            ["NotificationsController.MarkAllAsRead"] = "read state on the caller's own rows",
            ["NotificationsController.DismissNotification"] = "archive flag on the caller's own row",

            // Which types the caller's own bell shows. Every alert-rule notice (alert.*, alerts.*) always
            // shows, so no alert or excursion leaves anyone's bell. A tracker reminder, which can be turned
            // off, is not alert-rule or excursion state, and delivery by any channel is unchanged.
            ["NotificationsController.SetBellSetting"] = "the caller's own bell; alert-rule notices always show",
            ["NotificationsController.SetExternalSender"] = "whose notices from outside the caller gets; no alert comes from there",

            // Gated on alerts.read rather than alerts.readwrite, so a share or guest link holding
            // alerts.read can say it saw a firing alarm. AlertReceiptService appends one receipt per
            // viewer and touches no excursion, instance, mute or delivery, so escalation is unchanged
            // for everyone, including the caller.
            ["AlertsController.MarkSeen"] = "append-only receipt; changes no alert state",

            // A connected app's informational notices, gated on notifications.send. They are always
            // Info and Informational, touch no alert, excursion or rule, and reach no device.
            ["ExternalNotificationsController.Send"] = "informational notice gated on notifications.send; no alert state",
            ["ExternalNotificationsController.Withdraw"] = "archives the app's own notices; no alert state",
        };

    /// <summary>
    /// The two alert-surface writes that also accept a client device's capability scope, and why.
    /// <c>AlertsController.AcknowledgeExcursion</c> calls
    /// <c>IAlertAcknowledgementService.AcknowledgeExcursionAsync</c> outright, from a device toast's
    /// Acknowledge button. <c>NotificationsController.ExecuteAction</c> is a generic dispatcher:
    /// <c>InAppNotificationService.ExecuteActionAsync</c> hands the action to whichever
    /// <c>INotificationActionHandler</c> is registered for the notification's type, of which
    /// <c>AlertActionHandler</c> — the one that acknowledges the excursion — is only one.
    /// <c>NotificationActionAccess.Admit</c> confines the <c>device.notify</c> arm to
    /// <c>InAppNotificationType.AlertFiring</c> before dispatching, so a caller admitted only by that
    /// scope reaches no other handler; that check is pinned by <c>NotificationActionAccessTests</c>
    /// and <c>NotificationsControllerExecuteActionScopeTests</c>. Membership here is asserted
    /// exhaustively by <see cref="OnlyTheExcursionAckPaths_AcceptADeviceCapabilityScope"/> so the
    /// exception cannot spread to a third action unnoticed.
    /// </summary>
    private static readonly string[] DeviceCapabilityActions =
    [
        "AlertsController.AcknowledgeExcursion",
        "NotificationsController.ExecuteAction",
    ];

    [Fact]
    public void EveryAlertSurfaceWriteAction_RequiresAlertsReadWrite()
    {
        var ungated = new List<string>();
        var wrongScope = new List<string>();
        var checkedActions = 0;

        foreach (var controller in MonitoringControllers())
        {
            foreach (var action in WriteActions(controller))
            {
                var key = $"{controller.Name}.{action.Name}";
                if (Ungated.ContainsKey(key))
                    continue;

                checkedActions++;

                var required = RequiredScopes(controller, action).ToList();
                if (required.Count == 0)
                {
                    ungated.Add($"{key} [{string.Join(",", HttpVerbs(action))}]");
                    continue;
                }

                if (!required.Contains(Scope.AlertsReadWrite, StringComparer.Ordinal))
                    wrongScope.Add($"{key} requires {string.Join("/", required)}");
            }
        }

        // Sanity: the sweep must find the surface, or the assertions below pass vacuously. The
        // floor tracks the namespace sweep (31 gated write actions today: 21 carrying their own
        // [RequireScope] plus TrackersController's 10 declared ones), so a sweep that silently
        // narrows to a subset fails here rather than passing on the remainder.
        checkedActions.Should().BeGreaterThan(30,
            "the reflection scan should discover every write action under " + MonitoringNamespace);

        ungated.Should().BeEmpty(
            "a write on the alert surface must carry [RequireScope(alerts.readwrite)] or "
            + "[RequireDeclaredWriteScope], or be listed in Ungated with a reason. Unprotected: "
            + string.Join("; ", ungated));

        wrongScope.Should().BeEmpty(
            "every alert-surface write must name alerts.readwrite: " + string.Join("; ", wrongScope));
    }

    [Fact]
    public void EveryUngatedEntry_NamesALiveWriteAction()
    {
        // An entry left behind after its action was gated, renamed or deleted would silently excuse
        // a future action that reuses the name.
        var writeActions = MonitoringControllers()
            .SelectMany(c => WriteActions(c).Select(a => $"{c.Name}.{a.Name}"))
            .ToHashSet(StringComparer.Ordinal);

        Ungated.Keys.Should().BeSubsetOf(writeActions);
        writeActions.Should().Contain(DeviceCapabilityActions);
    }

    [Fact]
    public void OwnerSession_KeepsEveryAlertSurfaceWrite()
    {
        // A browser session is AuthType.SessionCookie, which carries no scopes of its own, so
        // membership is the whole authority and the owner's "*" is published raw.
        var ownerScopes = MemberScopeResolver.Resolve(
            new HashSet<string>(RoleSeeds.Permissions[RoleSeeds.Owner]),
            AuthType.SessionCookie,
            new HashSet<string>());

        ownerScopes.Should().Contain(Scope.FullAccess);

        foreach (var (controller, action) in GatedWriteActions())
        {
            Evaluate(controller, action, authenticated: true, ownerScopes)
                .Should().BeNull($"a tenant owner's session must keep {controller.Name}.{action.Name}");
        }
    }

    [Theory]
    [InlineData(RoleSeeds.Admin)]
    [InlineData(RoleSeeds.Caretaker)]
    public void SeedRoleHoldingAlertsReadWrite_KeepsEveryAlertSurfaceWrite(string role)
    {
        var scopes = MemberScopeResolver.Resolve(
            new HashSet<string>(RoleSeeds.Permissions[role]),
            AuthType.SessionCookie,
            new HashSet<string>());

        foreach (var (controller, action) in GatedWriteActions())
        {
            Evaluate(controller, action, authenticated: true, scopes)
                .Should().BeNull($"the {role} role holds alerts.readwrite, so it must keep {controller.Name}.{action.Name}");
        }
    }

    /// <summary>
    /// The read-only seed roles keep both excursion-acknowledgement paths and no other
    /// alert-surface write. None holds <c>alerts.readwrite</c> — Clinician and Follower hold
    /// <c>alerts.read</c>, Viewer no alert scope at all — so that gate denies them everywhere. But
    /// all list <see cref="Scope.DeviceNotify"/> outright in
    /// <see cref="RoleSeeds.Permissions"/> (and <see cref="MemberScopeResolver"/>
    /// would grant it anyway, as it gives <see cref="Scope.MemberPersonalScopes"/> to
    /// any member holding at least one permission), so the <c>device.notify</c> arm of each
    /// <see cref="DeviceCapabilityActions"/> gate admits them. This pins that matrix: a change that
    /// leaves one of them unable to stop an alert they are being shown, or that widens
    /// any other alert write to them, fails here.
    /// </summary>
    /// <remarks>
    /// The read-state actions on <c>NotificationsController</c> are not in
    /// <see cref="GatedWriteActions"/> — they carry no scope gate at all, for the reason recorded in
    /// <see cref="Ungated"/>, so these roles reach them too.
    /// </remarks>
    [Theory]
    [InlineData(RoleSeeds.Clinician)]
    [InlineData(RoleSeeds.Viewer)]
    [InlineData(RoleSeeds.Follower)]
    public void ReadOnlySeedRole_KeepsBothExcursionAckPathsAndNoOtherAlertSurfaceWrite(string role)
    {
        var permissions = new HashSet<string>(RoleSeeds.Permissions[role]);
        var scopes = MemberScopeResolver.Resolve(permissions, AuthType.SessionCookie, new HashSet<string>());

        scopes.Should().NotContain(Scope.AlertsReadWrite);
        scopes.Should().NotContain(Scope.FullAccess);
        permissions.Should().Contain(Scope.DeviceNotify,
            $"the {role} seed role lists device.notify in its own permission set");
        scopes.Should().Contain(Scope.DeviceNotify);

        foreach (var (controller, action) in GatedWriteActions())
        {
            var key = $"{controller.Name}.{action.Name}";
            var result = Evaluate(controller, action, authenticated: true, scopes);

            if (DeviceCapabilityActions.Contains(key, StringComparer.Ordinal))
            {
                result.Should().BeNull(
                    $"a {role} member holds device.notify, which {key} accepts alongside alerts.readwrite");
            }
            else
            {
                result.Should().BeOfType<ScopeForbiddenResult>(
                    $"the {role} role holds no alerts.readwrite, so it must not reach {key}");
            }
        }
    }

    [Fact]
    public void AnAlertsAcknowledgeCaller_ReachesOnlyTheSnooze()
    {
        var reached = GatedWriteActions()
            .Where(x => Evaluate(x.Controller, x.Action, authenticated: true,
                new HashSet<string> { Scope.AlertsAcknowledge }) is null)
            .Select(x => $"{x.Controller.Name}.{x.Action.Name}");

        reached.Should().BeEquivalentTo(["AlertsController.SnoozeInstance"]);
    }

    [Fact]
    public void ReadOnlyGuestSession_IsDeniedEveryAlertSurfaceWrite()
    {
        // The widest grant a guest link can hold: ValidateGrantScopes caps a guest at
        // AllowedGuestScopes, which is read-only and includes alerts.read. MemberScopeMiddleware
        // publishes Normalize() of exactly that list for AuthType.Guest — no membership widening.
        var stored = Scope.ValidateGrantScopes(
            Scope.AllowedGuestScopes, OAuthGrantTypes.Guest);
        var guestScopes = Scope.Normalize(stored);

        guestScopes.Should().Contain(Scope.AlertsRead);
        guestScopes.Should().NotContain(Scope.AlertsReadWrite);
        guestScopes.Should().NotContain(Scope.DeviceNotify);

        foreach (var (controller, action) in GatedWriteActions())
        {
            Evaluate(controller, action, authenticated: true, guestScopes)
                .Should().BeOfType<ScopeForbiddenResult>(
                    $"a read-only guest session must not reach {controller.Name}.{action.Name}");
        }
    }

    [Fact]
    public void UnauthenticatedCaller_IsDeniedEveryAlertSurfaceWrite()
    {
        foreach (var (controller, action) in GatedWriteActions())
        {
            Evaluate(controller, action, authenticated: false, new HashSet<string> { Scope.AlertsReadWrite })
                .Should().BeOfType<UnauthorizedResult>(
                    $"{controller.Name}.{action.Name} must reject an unauthenticated caller");
        }
    }

    [Fact]
    public void WildcardGrant_KeepsEveryAlertSurfaceWrite()
    {
        // A legacy api-secret and an instance-key service credential both normalise to "*", and
        // production direct grants carry it too.
        var wildcard = new HashSet<string> { Scope.FullAccess };

        Scope.Satisfies(wildcard, Scope.AlertsReadWrite).Should().BeTrue();

        foreach (var (controller, action) in GatedWriteActions())
        {
            Evaluate(controller, action, authenticated: true, wildcard)
                .Should().BeNull($"a full-access grant must keep {controller.Name}.{action.Name}");
        }
    }

    [Fact]
    public void CompanionDeviceGrant_KeepsTheExcursionAckPathsAndNothingElse()
    {
        // Even a tenant OWNER's companion token resolves without alerts.readwrite: an OAuth access
        // token is a scoped credential, so membership is intersected with the grant rather than
        // replacing it, and the grant never asked for a write scope.
        var companionScopes = MemberScopeResolver.Resolve(
            new HashSet<string>(RoleSeeds.Permissions[RoleSeeds.Owner]),
            AuthType.OAuthAccessToken,
            Scope.Normalize(CompanionGrantScopes).ToHashSet());

        companionScopes.Should().Contain(Scope.DeviceNotify);
        companionScopes.Should().NotContain(Scope.AlertsReadWrite);
        companionScopes.Should().NotContain(Scope.FullAccess);

        foreach (var (controller, action) in GatedWriteActions())
        {
            var key = $"{controller.Name}.{action.Name}";
            var result = Evaluate(controller, action, authenticated: true, companionScopes);

            if (DeviceCapabilityActions.Contains(key, StringComparer.Ordinal))
            {
                result.Should().BeNull(
                    $"the Acknowledge action posts to {key} with the device's own grant");
            }
            else
            {
                result.Should().BeOfType<ScopeForbiddenResult>(
                    $"a device capability grant must not reach {key}");
            }
        }
    }

    [Fact]
    public void OnlyTheExcursionAckPaths_AcceptADeviceCapabilityScope()
    {
        var accepting = GatedWriteActions()
            .Where(x => RequiredScopes(x.Controller, x.Action)
                .Any(Scope.MemberPersonalScopes.Contains))
            .Select(x => $"{x.Controller.Name}.{x.Action.Name}")
            .ToList();

        accepting.Should().BeEquivalentTo(DeviceCapabilityActions,
            "device.notify / device.actuate are held by every member with any permission, so "
            + "accepting one widens the gate to a read-only member — only the two excursion "
            + "acknowledgement paths may do so, and ExecuteAction narrows its arm to an "
            + "alert.firing notification through NotificationActionAccess.Admit");
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────────

    private static Assembly ApiAssembly => typeof(RequireScopeAttribute).Assembly;

    private static IEnumerable<Type> MonitoringControllers() =>
        ApiAssembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false }
                        && typeof(ControllerBase).IsAssignableFrom(t)
                        && t.Namespace == MonitoringNamespace)
            .OrderBy(t => t.Name, StringComparer.Ordinal);

    /// <summary>Every alert-surface write action that is expected to carry a gate.</summary>
    private static IEnumerable<(Type Controller, MethodInfo Action)> GatedWriteActions() =>
        MonitoringControllers()
            .SelectMany(c => WriteActions(c).Select(a => (Controller: c, Action: a)))
            .Where(x => !Ungated.ContainsKey($"{x.Controller.Name}.{x.Action.Name}"));

    private static IEnumerable<MethodInfo> WriteActions(Type controller) =>
        controller.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(action => HttpVerbs(action).Overlaps(WriteVerbs))
            .OrderBy(a => a.Name, StringComparer.Ordinal);

    private static HashSet<string> HttpVerbs(MethodInfo action) =>
        action.GetCustomAttributes(inherit: true)
            .OfType<IActionHttpMethodProvider>()
            .SelectMany(a => a.HttpMethods)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The scopes an action's gate requires: an explicit <see cref="RequireScopeAttribute"/>, or the
    /// controller's <see cref="IWriteScopedController.WriteScope"/> when it defers to
    /// <see cref="RequireDeclaredWriteScopeAttribute"/>. Empty when the action carries neither.
    /// </summary>
    private static IEnumerable<string> RequiredScopes(Type controller, MethodInfo action)
    {
        var attributes = action.GetCustomAttributes(inherit: true);

        foreach (var scope in attributes.OfType<RequireScopeAttribute>().SelectMany(a => a.Scopes))
            yield return scope;

        if (attributes.Any(a => a is RequireDeclaredWriteScopeAttribute)
            && ControllerInstance(controller) is IWriteScopedController declared)
            yield return declared.WriteScope;
    }

    private static IActionResult? Evaluate(
        Type controller, MethodInfo action, bool authenticated, IReadOnlySet<string> grantedScopes) =>
        ActionGate.Evaluate(
            controller, action, grantedScopes, authenticated ? new AuthContext { IsAuthenticated = true } : null);

    /// <summary>
    /// A controller instance for reading <see cref="IWriteScopedController.WriteScope"/>. The getter
    /// returns a constant, so the controller is left unconstructed — these controllers take services
    /// with no mockable constructor.
    /// </summary>
    private static object ControllerInstance(Type controller) =>
        RuntimeHelpers.GetUninitializedObject(controller);
}
