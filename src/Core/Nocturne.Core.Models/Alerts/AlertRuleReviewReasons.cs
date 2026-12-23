namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// Values of an alert rule's review reason: why a data repair changed or disabled the rule, so
/// its owner is shown it until the next edit.
/// </summary>
/// <remarks>
/// Stored as plain strings rather than an enum column: an enum converter throws on a value it does
/// not know, and one unreadable rule stops every rule of its tenant being read.
/// </remarks>
public static class AlertRuleReviewReasons
{
    private const char Separator = ',';

    /// <summary>The width of the column that holds the <see cref="Stored"/> text.</summary>
    public const int MaxStoredLength = 64;

    /// <summary>
    /// <paramref name="reasons"/> as the column holds them, or null for none. Any two fit. Of three,
    /// <see cref="ConditionTypeUnrecognized"/> is left out: the rule it is stored on also has a body
    /// its stand-in type does not read, which is listed as a condition issue.
    /// </summary>
    public static string? Stored(IEnumerable<string> reasons)
    {
        var distinct = reasons.Distinct().ToList();
        var text = string.Join(Separator, distinct);
        if (text.Length > MaxStoredLength)
            text = string.Join(Separator, distinct.Where(r => r != ConditionTypeUnrecognized));
        return text.Length == 0 ? null : text;
    }

    /// <summary>The reasons in a <see cref="Stored"/> text.</summary>
    public static IReadOnlyList<string> Read(string? stored) =>
        stored?.Split(Separator, StringSplitOptions.RemoveEmptyEntries) ?? [];

    /// <summary>
    /// A rule stored before the alerts redesign, in a shape the engine reads wrongly, rewritten to
    /// the shape it was meant to have. Its confirmation readings and hysteresis were dropped with
    /// their columns, so it fires on the first reading that meets its condition.
    /// </summary>
    public const string LegacyConditionConverted = "legacy_condition_converted";

    /// <summary>
    /// <see cref="LegacyConditionConverted"/> for a rule with a glucose threshold that is missing,
    /// not a number, or below 40 mg/dL once converted (likely a mmol/L value typed into an mg/dL
    /// field).
    /// </summary>
    public const string LegacyThresholdImplausible = "legacy_threshold_implausible";

    /// <summary>
    /// A rule whose condition type no evaluator knows. It was disabled; its condition is kept.
    /// </summary>
    public const string ConditionTypeUnrecognized = "condition_type_unrecognized";

    /// <summary>A rule whose severity was not a known one. It was made critical.</summary>
    public const string SeverityUnrecognized = "severity_unrecognized";

    /// <summary>
    /// A rule whose site or sensor age, stored in hours or days, was not a whole number of minutes
    /// when its condition moved to whole minutes. It was rounded toward the side that alerts no
    /// later (docs/alerts/engine-semantics.md §1.5).
    /// </summary>
    public const string ConditionDurationRounded = "condition_duration_rounded";
}
