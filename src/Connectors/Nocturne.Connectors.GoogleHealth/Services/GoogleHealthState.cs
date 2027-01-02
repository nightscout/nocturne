using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.GoogleHealth.Services;

/// <summary>
///     The keys Google Health keeps in its two state slots, and what they mean together. The resume
///     slot holds <see cref="LastSyncedTo"/> and the historical import's owed range,
///     <see cref="BackfillFloor"/> up to <see cref="BackfillCursor"/>; the vendor slot holds
///     <see cref="BackfillChunkDays"/>, <see cref="Inventory"/> and <see cref="NightsRead"/>.
/// </summary>
/// <remarks>
///     None of the resume keys is a declared stamp, so a cursor reset clears none of them. The range
///     is owed history. <see cref="LastSyncedTo"/> is how far the live sync reached and has no stored
///     data to fall back on: without it the live sync starts at midnight UTC, so clearing it on a
///     reset that then fails would give up what lies between. A reset that re-reads every selected
///     type moves it to its own end.
/// </remarks>
public static class GoogleHealthState
{
    /// <summary>Resume: the end of the last live sync that covered every selected type.</summary>
    public const string LastSyncedTo = "lastSyncedTo";

    /// <summary>Resume: when the last live sync that read the measured types of the last days again began.</summary>
    public const string LookedBackAt = "lookedBackAt";

    /// <summary>Resume: the oldest UTC day the historical import has brought in.</summary>
    public const string BackfillCursor = "backfillCursorDate";

    /// <summary>Resume: the oldest UTC day the historical import is aiming for.</summary>
    public const string BackfillFloor = "backfillFloorDate";

    /// <summary>Vendor: the days a historical window is cut to after one failed, while that month is retried.</summary>
    public const string BackfillChunkDays = "backfillChunkDays";

    /// <summary>
    /// Vendor: the nights the last live sync read, each with the hash of what it stored, so a night that did not
    /// change is not written again by every sync.
    /// </summary>
    public const string NightsRead = "nightsRead";

    /// <summary>
    /// Vendor: the scopes the last sign-in asked Google for (<c>string[]</c>). A supported scope the grant
    /// lacks and the sign-in asked for was declined, so the person is not asked for it again.
    /// </summary>
    public const string AskedScopes = "askedScopes";

    /// <summary>Vendor: the data scan of the current session (<c>GoogleHealthInventoryItem[]</c>).</summary>
    public const string Inventory = "inventory";

    /// <summary>Vendor: the data types the stored failure names (<see cref="GoogleHealthFailedTypes"/>).</summary>
    public const string FailedTypes = "failedTypes";

    /// <summary>The floor of a range stored without one, and the earliest an import may start.</summary>
    public static readonly DateTime EarliestSupportedDate = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    ///     Whether the historical import has brought in everything it aims for: its cursor has reached
    ///     its floor. A floor moved below a finished cursor makes it unfinished again.
    /// </summary>
    public static bool BackfillComplete(DateTime? cursor, DateTime? floor) =>
        cursor is { } reached && reached <= (floor ?? EarliestSupportedDate);
}

/// <summary>
///     The data types a failure names, kept beside the connector's stored
///     <see cref="ConnectorSyncReason"/>, which cannot carry them.
/// </summary>
/// <param name="Reason">
///     The reason the failure was stored under. The types say nothing about any other one, which a writer
///     that names no types can store later.
/// </param>
public sealed record GoogleHealthFailedTypes(ConnectorSyncReason Reason, string[] DataTypes)
{
    /// <summary>What to keep for a failure, or null when it names no supported data type.</summary>
    public static JsonNode? Of(ConnectorSyncReason reason, IEnumerable<string>? dataTypes)
    {
        var types = GoogleHealthErrorCode.Supported(dataTypes);
        return types.Length == 0 ? null : JsonSerializer.SerializeToNode(new GoogleHealthFailedTypes(reason, types));
    }

    /// <summary>The types <paramref name="stored"/> names for <paramref name="reason"/>; empty when it holds none.</summary>
    public static string[] Read(JsonNode? stored, ConnectorSyncReason? reason)
    {
        try
        {
            return stored?.Deserialize<GoogleHealthFailedTypes>() is { } failed && failed.Reason == reason
                ? GoogleHealthErrorCode.Supported(failed.DataTypes)
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
