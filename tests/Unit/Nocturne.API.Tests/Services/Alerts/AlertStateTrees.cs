namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>Stored condition trees that read the state of another rule's alert.</summary>
internal static class AlertStateTrees
{
    private const string NotFiringNode =
        """{"schema_version":2,"type":"not","not":{"child":{"type":"alert_state","alert_state":{"alert_id":"ID","state":"firing"}}}}""";

    /// <summary>A tree that is true while <paramref name="rule"/> has no alert open.</summary>
    public static string NotFiring(Guid rule) => NotFiringNode.Replace("ID", rule.ToString());

    /// <summary>A client configuration whose snooze conditions are <see cref="NotFiring"/>.</summary>
    public static string Snoozing(Guid rule, bool smart = true) =>
        """{"snooze":{"smartSnooze":SMART,"conditions":[NODE]}}"""
            .Replace("SMART", smart ? "true" : "false").Replace("NODE", NotFiring(rule));
}
