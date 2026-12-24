namespace Nocturne.Core.Models;

/// <summary>
/// The fields of an xDrip step upload that a served step record repeats beside its own <c>metric</c> and
/// <c>mills</c>.
/// </summary>
public static class XDripStepKeys
{
    public const string Steps = "steps";

    /// <summary>xDrip's own spelling of a record's time.</summary>
    public const string Time = "timeStamp";

    /// <summary>
    /// Whether <paramref name="key"/> only repeats what <paramref name="activity"/> already says, as it does on a
    /// document another Nocturne served, the only one with a <c>metric</c>. Fingerprints leave it out: a source
    /// that starts to serve it would otherwise make every stored step record read as edited, and its old values
    /// would replace what a person corrected since.
    /// </summary>
    public static bool IsRepeated(Activity activity, string key) =>
        key is Steps or Time && activity.AdditionalProperties?.ContainsKey("metric") == true;
}
