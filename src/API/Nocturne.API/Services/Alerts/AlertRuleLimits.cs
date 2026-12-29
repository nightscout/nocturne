using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The largest rule a request may save or replay. A rule that is stored already is evaluated whatever its
/// size, so an alert that was accepted keeps firing.
/// </summary>
public static class AlertRuleLimits
{
    /// <summary>Characters in a rule's body or in its auto-resolve tree. A condition is about 100.</summary>
    public const int MaxTreeLength = 64 * 1024;

    /// <summary>Conditions in the body and the auto-resolve tree together, far above what a person puts in one rule.</summary>
    public const int MaxConditions = 200;

    /// <summary>
    /// Different states the <c>state_span_active</c> conditions name. Each is a query at every evaluation, and
    /// a replay evaluates a day at 5-minute steps or closer.
    /// </summary>
    public const int MaxStates = 10;

    /// <summary>
    /// Channels in one rule. Room for every member and chat of a large team: a send goes to one channel after
    /// the other, each with up to <see cref="Webhooks.WebhookRequestSender.MaxUrls"/> addresses.
    /// </summary>
    public const int MaxChannels = 50;

    /// <summary>
    /// As <see cref="Refusal(AlertConditionType, string, string)"/>, for the smart-snooze conditions of a
    /// <paramref name="clientConfiguration"/>, whether or not smart snooze is on.
    /// </summary>
    public static string? SnoozeRefusal(string? clientConfiguration)
    {
        if (SmartSnoozeConditions.StoredConditions(clientConfiguration) is not { } conditions)
            return null;
        if (conditions.GetRawText().Length > MaxTreeLength)
            return TooLong;
        try
        {
            return Refusal(AlertConditionType.Composite, SmartSnoozeConditions.AndBody(conditions), null);
        }
        catch (ArgumentException)
        {
            // The JSON object model refuses an object that names a field twice, and the sweep reads the
            // conditions with it.
            return "A snooze condition names a field twice.";
        }
    }

    private static readonly string TooLong = $"The conditions of a rule can have at most {MaxTreeLength} characters.";

    /// <summary>Why a request may not save or replay the trees, or null when they are inside the limits.</summary>
    public static string? Refusal(AlertConditionType type, string conditionParams, string? autoResolveParams)
    {
        if (conditionParams.Length > MaxTreeLength || autoResolveParams?.Length > MaxTreeLength)
            return TooLong;

        int conditions, states;
        try
        {
            (conditions, states) = RuleDataNeeds.SizeOf(type, conditionParams, autoResolveParams);
        }
        catch (RustAlertEngineException)
        {
            // Not a matter of size: the validator or the replay answers for a tree the engine cannot read.
            return null;
        }

        if (conditions > MaxConditions)
            return $"A rule can have at most {MaxConditions} conditions.";
        return states > MaxStates
            ? $"The conditions of a rule can name at most {MaxStates} different states."
            : null;
    }
}
