using System.Reflection;
using System.Runtime.CompilerServices;
using Nocturne.API.Attributes;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// The words shown for the Follower role promise that it changes nothing. The write guards of each plane check that
/// a write names a scope; this one that the scopes of the role reach no write but the listed ones.
/// </summary>
public class FollowerRoleWriteTests
{
    private static readonly string[] WriteVerbs = ["POST", "PUT", "PATCH", "DELETE"];

    private static readonly IReadOnlySet<string> Held =
        Scope.NormalizeMemberPermissions(RoleSeeds.Permissions[RoleSeeds.Follower]);

    private static readonly string[] Admitted =
    [
        // Reads that take a body.
        "AlertReplayController.Replay", "AlertReplayController.ReplayDryRun", "AlertReplayController.FindFirings",
        // For the caller alone: seen, or stopped for them.
        "AlertsController.MarkSeen", "AlertsController.AcknowledgeExcursion", "NotificationsController.ExecuteAction",
        // What the caller's own TV showed, for the history of the alert.
        "ClientDevicesController.ReportShown", "ClientDevicesController.ReportSeen",
        // The caller's own phones.
        "ClientDevicesController.Register", "ClientDevicesController.Rename", "ClientDevicesController.Revoke",
        "AppPushTokensController.RegisterAppPushToken", "AppPushTokensController.UpdateAppPushToken",
        "AppPushTokensController.RemoveAppPushToken",
    ];

    [Fact]
    public void TheScopesOfTheRole_AdmitItToNoOtherWrite()
    {
        var admitted = new List<string>();
        var refused = 0;
        foreach (var controller in ControllerActionReflection.GetControllers())
        {
            foreach (var action in ControllerActionReflection.GetActionMethods(controller))
            {
                if (!ControllerActionReflection.GetHttpMethods(action).Intersect(WriteVerbs, StringComparer.OrdinalIgnoreCase).Any())
                    continue;

                var gates = GatesOf(controller, action).ToList();
                if (gates.Count == 0)
                    continue;
                if (gates.All(open => open))
                    admitted.Add($"{controller.Name}.{action.Name}");
                else
                    refused++;
            }
        }

        refused.Should().BeGreaterThan(100, "the scan must find the writes");
        admitted.Should().BeEquivalentTo(Admitted);
    }

    /// <summary>Whether the role passes each scope requirement of the action.</summary>
    private static IEnumerable<bool> GatesOf(Type controller, MethodInfo action)
    {
        foreach (var gate in action.GetCustomAttributes<RequireScopeAttribute>().Concat(controller.GetCustomAttributes<RequireScopeAttribute>()))
        {
            yield return gate.RequiresAll
                ? gate.Scopes.All(scope => Scope.Satisfies(Held, scope))
                : gate.Scopes.Any(scope => Scope.Satisfies(Held, scope));
        }

        if (action.GetCustomAttribute<RequireDeclaredWriteScopeAttribute>() is not null)
            yield return Scope.Satisfies(Held, ((IWriteScopedController)RuntimeHelpers.GetUninitializedObject(controller)).WriteScope);
    }
}
