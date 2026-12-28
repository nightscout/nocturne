namespace Nocturne.Core.Constants;

/// <summary>
/// The carb intakes a connector writes for its own food logs when a person counts that connector's meals
/// as carbs: one per log, at the time it was eaten, keyed by the connector food entry it holds.
/// </summary>
/// <remarks>
/// <para>
/// Such an intake is a food log itself, so it is never offered as the meal of another food log.
/// </para>
/// <para>
/// A loop doses against the carbs it reads from the legacy treatment API, so only a log that reached
/// Nocturne as it was eaten is served there (<see cref="Live"/>). One imported later, or one changed after
/// a loop could have read it, is <see cref="Held"/>: it counts in Nocturne's own carbs on board, meals and
/// reports, and never reaches a loop.
/// </para>
/// </remarks>
public static class FoodLogCarbs
{
    /// <summary>The start of the sync identifier of every such carb intake.</summary>
    public const string SyncIdentifierPrefix = "food-log:";

    /// <summary>The end of the sync identifier of an intake the legacy treatment API serves.</summary>
    public const string LiveSuffix = ":live";

    /// <summary>The end of the sync identifier of an intake kept from the legacy treatment API.</summary>
    public const string HeldSuffix = ":held";

    /// <summary>The start of the sync identifiers an intake of the food entry <paramref name="entryId"/> may have.</summary>
    public static string KeyOf(Guid entryId) => SyncIdentifierPrefix + entryId.ToString("N");

    /// <summary>The sync identifier of a served intake of the food entry <paramref name="entryId"/>.</summary>
    public static string Live(Guid entryId) => KeyOf(entryId) + LiveSuffix;

    /// <summary>The sync identifier of a held intake of the food entry <paramref name="entryId"/>.</summary>
    public static string Held(Guid entryId) => KeyOf(entryId) + HeldSuffix;

    /// <summary>
    /// The sync identifiers that name the same record as <paramref name="syncIdentifier"/>: both forms of a food
    /// log's, which is one meal whichever it is stored under, and for any other record its own alone.
    /// </summary>
    public static IReadOnlyList<string> FormsOf(string syncIdentifier) =>
        LogKeyOf(syncIdentifier) is { } log ? [log + LiveSuffix, log + HeldSuffix] : [syncIdentifier];

    private static string? LogKeyOf(string syncIdentifier) =>
        !syncIdentifier.StartsWith(SyncIdentifierPrefix, StringComparison.Ordinal) ? null
        : syncIdentifier.EndsWith(LiveSuffix, StringComparison.Ordinal) ? syncIdentifier[..^LiveSuffix.Length]
        : syncIdentifier.EndsWith(HeldSuffix, StringComparison.Ordinal) ? syncIdentifier[..^HeldSuffix.Length]
        : null;

    /// <summary>Whether a carb intake stored under <paramref name="syncIdentifier"/> is one a connector wrote for its own food log.</summary>
    public static bool IsFoodLog(string? syncIdentifier) =>
        syncIdentifier?.StartsWith(SyncIdentifierPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// Whether the legacy treatment API may serve a carb intake stored under <paramref name="syncIdentifier"/>:
    /// any intake that is not a food log's, and a food log's only when it is <see cref="Live"/>.
    /// </summary>
    public static bool ServedToLoops(string? syncIdentifier) =>
        !IsFoodLog(syncIdentifier) ||
        syncIdentifier!.EndsWith(LiveSuffix, StringComparison.Ordinal);
}
