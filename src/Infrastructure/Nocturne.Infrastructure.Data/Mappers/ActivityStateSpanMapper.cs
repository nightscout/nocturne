using System.Text.Json;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>
/// Mapper for converting between Activity and StateSpan for v1 API compatibility.
/// Activities are stored as StateSpans with categories: Exercise, Illness, Travel, Motion.
/// </summary>
public static class ActivityStateSpanMapper
{
    /// <summary>
    /// The activity type xDrip posts for each detected motion class. Each record marks the start of
    /// a state that lasts until the next, so it is stored as a <see cref="StateSpanCategory.Motion"/>
    /// span whose state is the record's <c>class</c>.
    /// </summary>
    public const string MotionClassType = "motion-class";

    private const string MotionClassKey = "class";

    /// <summary>The metadata key a night uploaded as an activity keeps the activity's type under.</summary>
    internal const string SleepActivityTypeKey = "v1ActivityType";

    /// <summary>The metadata keys an activity can say of a night (<see cref="BuildSleepMetadata"/>).</summary>
    internal static readonly string[] SleepMetadataKeys =
        ["description", "notes", "name", UploadedAppFields.EnteredByKey, SleepActivityTypeKey];

    /// <summary>
    /// The <c>enteredBy</c> a Nightscout client is served for an activity span that no uploader named.
    /// </summary>
    public const string UnsourcedEnteredBy = "nightscout";

    /// <summary>
    /// Activity type strings that map to Exercise category
    /// </summary>
    private static readonly string[] ExerciseTypes =
    [
        "exercise",
        "running",
        "walking",
        "cycling",
        "swimming",
        "hiking",
        "gym",
        "workout",
        "sports",
        "activity"
    ];

    /// <summary>
    /// Activity type strings that map to Illness category
    /// </summary>
    private static readonly string[] IllnessTypes = ["illness", "sick", "fever", "cold", "flu", "unwell"];

    /// <summary>
    /// Activity type strings that map to Travel category
    /// </summary>
    private static readonly string[] TravelTypes = ["travel", "timezone", "flight", "trip", "vacation"];

    /// <summary>
    /// Categories that represent Activity records in StateSpan storage.
    /// Sleep is excluded because sleep data lives in the dedicated sleep_sessions table.
    /// </summary>
    public static readonly StateSpanCategory[] ActivityCategories =
    [
        StateSpanCategory.Exercise,
        StateSpanCategory.Illness,
        StateSpanCategory.Travel,
        StateSpanCategory.Motion
    ];

    /// <summary><see cref="ActivityRouting.SleepSessionSource"/> as a sleep session row stores it.</summary>
    public static readonly string StoredSleepSessionSource = ActivityRouting.SleepSessionSource.ToString();

    private static readonly TimeSpan LengthOfANewNight = TimeSpan.FromHours(8);

    private static TimeSpan? LengthOf(Activity activity) =>
        activity.Duration is > 0 and var minutes ? TimeSpan.FromMinutes(minutes) : null;

    /// <summary>
    /// Where a stored record ends once an activity sent without a duration is written over it: an activity that leaves out
    /// the length does not say that there is none, so the record keeps its own, from the <paramref name="start"/> it is given.
    /// </summary>
    internal static DateTime EndOfKeptLength(DateTime start, DateTime storedStart, DateTime storedEnd) =>
        start + (storedEnd - storedStart);

    /// <summary>
    /// Projects a v1 Activity with a sleep-type into a <see cref="SleepSession"/>.
    /// </summary>
    public static SleepSession ToSleepSession(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);

        var start = activity.Mills.ToUtcDateTime();
        var length = LengthOf(activity);
        var end = start + (length ?? LengthOfANewNight);

        var durationMs = (long)(end - start).TotalMilliseconds;

        var isNap = string.Equals(activity.Type, "nap", StringComparison.OrdinalIgnoreCase);

        var session = new SleepSession
        {
            StartTime = start,
            EndTime = end,
            Type = isNap ? SleepSessionType.Nap : SleepSessionType.Overnight,
            DetectionMethod = SleepDetectionMethod.Manual,
            DurationMs = durationMs,
            TotalSleepMs = durationMs,
            Metadata = BuildSleepMetadata(activity),
            DataSource = activity.DataSource,
            SentAsActivity = true,
            SentWithoutLength = length is null,
        };
        ActivityRouting.KeySleepSession(session, activity.Id);
        return session;
    }

    /// <summary>
    /// Projects a <see cref="SleepSession"/> back to a v1 <see cref="Activity"/>.
    /// </summary>
    public static Activity SleepSessionToActivity(SleepSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        var durationMinutes = (session.EndTime - session.StartTime).TotalMinutes;

        return new Activity
        {
            Id = ActivityRouting.SleepActivityId(session),
            UpstreamIdentifier = session.OriginalId,
            Mills = session.StartMills,
            Type = session.Type == SleepSessionType.Nap ? "nap" : "sleep",
            Duration = durationMinutes,
            Description = MetadataString(session, "description"),
            Notes = MetadataString(session, "notes"),
            Name = MetadataString(session, "name"),
            EnteredBy = MetadataString(session, UploadedAppFields.EnteredByKey) ?? session.SourceApp ?? "nocturne",
            CreatedAt = MapperHelpers.CreatedAtFromReading(session.StartTime),
        };
    }

    /// <summary>
    /// Reads a string field stashed in <see cref="SleepSession.Metadata"/> by
    /// <see cref="BuildSleepMetadata"/>. Tolerates the value arriving either as a
    /// raw string (pre-persist) or a <see cref="JsonElement"/> (after a DB round-trip).
    /// </summary>
    private static string? MetadataString(SleepSession session, string key)
    {
        if (session.Metadata is null || !session.Metadata.TryGetValue(key, out var value))
            return null;

        return KeptField.LenientString(value);
    }

    /// <summary>
    /// Determines the StateSpanCategory for an activity type string
    /// </summary>
    /// <param name="activityType">The activity type string (e.g., "exercise", "sleep")</param>
    /// <returns>The corresponding StateSpanCategory</returns>
    public static StateSpanCategory GetCategoryForType(string? activityType)
    {
        if (string.IsNullOrEmpty(activityType))
            return StateSpanCategory.Exercise;

        if (string.Equals(activityType, MotionClassType, StringComparison.Ordinal))
            return StateSpanCategory.Motion;

        var lowerType = activityType.ToLowerInvariant();

        if (IllnessTypes.Any(t => lowerType.Contains(t)))
            return StateSpanCategory.Illness;

        if (TravelTypes.Any(t => lowerType.Contains(t)))
            return StateSpanCategory.Travel;

        // Default to Exercise for any unrecognized activity
        return StateSpanCategory.Exercise;
    }

    /// <summary>
    /// Determines if a StateSpan represents an Activity record
    /// </summary>
    /// <param name="stateSpan">The StateSpan to check</param>
    /// <returns>True if the StateSpan represents an Activity</returns>
    public static bool IsActivityStateSpan(StateSpan stateSpan)
    {
        if (stateSpan == null)
            return false;

        return ActivityCategories.Contains(stateSpan.Category);
    }

    /// <summary>
    /// Converts an Activity to a StateSpan
    /// </summary>
    /// <param name="activity">The Activity to convert</param>
    /// <returns>A StateSpan representation of the Activity</returns>
    public static StateSpan ToStateSpan(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);

        var category = GetCategoryForType(activity.Type);

        var stateSpan = new StateSpan
        {
            Category = category,
            State = (category == StateSpanCategory.Motion && activity.AdditionalProperties is { } props
                    ? GetMetadataString(props, MotionClassKey)
                    : null)
                ?? activity.Type ?? category.ToString().ToLowerInvariant(),
            StartTimestamp = activity.Mills.ToUtcDateTime(),
            EndTimestamp = CalculateEndTimestamp(activity, category),
            SentWithoutLength = LengthOf(activity) is null,
            // The source scopes a resume watermark and decides who may claim the span. EnteredBy is
            // a name anyone may type, so it is kept in the metadata only.
            Source = activity.DataSource,
            OriginalId = activity.Id,
            Metadata = BuildMetadata(activity)
        };

        return stateSpan;
    }

    /// <summary>
    /// Converts a StateSpan back to an Activity
    /// </summary>
    /// <param name="stateSpan">The StateSpan to convert</param>
    /// <returns>An Activity representation of the StateSpan, or null if not an Activity category</returns>
    public static Activity? ToActivity(StateSpan stateSpan)
    {
        if (stateSpan == null || !IsActivityStateSpan(stateSpan))
            return null;

        var isMotion = stateSpan.Category == StateSpanCategory.Motion;
        var activity = new Activity
        {
            Id = stateSpan.OriginalId ?? stateSpan.Id,
            Mills = stateSpan.StartMills,
            Type = isMotion ? MotionClassType : stateSpan.State,
            EnteredBy = stateSpan.Source ?? UnsourcedEnteredBy,
            DataSource = stateSpan.Source,
            Duration = isMotion ? null : CalculateDuration(stateSpan)
        };

        // Extract metadata values
        if (stateSpan.Metadata != null)
        {
            activity.Description = GetMetadataString(stateSpan.Metadata, "description");
            activity.Notes = GetMetadataString(stateSpan.Metadata, "notes");
            activity.Name = GetMetadataString(stateSpan.Metadata, "name");
            activity.EnteredBy = GetMetadataString(stateSpan.Metadata, UploadedAppFields.EnteredByKey) ?? activity.EnteredBy;
            activity.Intensity = GetMetadataString(stateSpan.Metadata, "intensity");
            activity.DateString = GetMetadataString(stateSpan.Metadata, "dateString");
            activity.CreatedAt = GetMetadataString(stateSpan.Metadata, "createdAt");
            activity.DistanceUnits = GetMetadataString(stateSpan.Metadata, "distanceUnits");
            activity.EnergyUnits = GetMetadataString(stateSpan.Metadata, "energyUnits");

            activity.Distance = stateSpan.Metadata.TryReadDouble("distance");
            activity.Energy = stateSpan.Metadata.TryReadDouble("energy");
            activity.Timestamp = GetMetadataLong(stateSpan.Metadata, "timestamp");
            activity.UtcOffset = GetMetadataInt(stateSpan.Metadata, "utcOffset");

            // Restore additional properties if present
            if (stateSpan.Metadata.TryGetValue("additionalProperties", out var additionalProps))
            {
                activity.AdditionalProperties = ExtractDictionary(additionalProps);
            }
        }

        return activity;
    }

    /// <summary>
    /// The start plus the duration. An exercise sent with no duration ends at its start, as an exercise
    /// treatment does: the record says when it was, not that it goes on. An illness, a trip or a motion state
    /// sent with none goes on until it is ended. The store decides when one is written over a stored record
    /// (<see cref="Nocturne.Infrastructure.Data.Repositories.StateSpanRepository"/>).
    /// </summary>
    private static DateTime? CalculateEndTimestamp(Activity activity, StateSpanCategory category)
    {
        var start = activity.Mills.ToUtcDateTime();
        if (LengthOf(activity) is { } length)
            return start + length;

        return category == StateSpanCategory.Exercise ? start : null;
    }

    /// <summary>
    /// The minutes from start to end, or null for a span with no length, which was sent with no duration
    /// (<see cref="CalculateEndTimestamp"/>).
    /// </summary>
    private static double? CalculateDuration(StateSpan stateSpan) =>
        stateSpan.EndTimestamp is { } end && end > stateSpan.StartTimestamp
            ? (end - stateSpan.StartTimestamp).TotalMinutes
            : null;

    /// <summary>
    /// Builds the metadata dictionary from activity properties
    /// </summary>
    private static Dictionary<string, object>? BuildMetadata(Activity activity)
    {
        var metadata = new Dictionary<string, object>();

        if (!string.IsNullOrEmpty(activity.Description))
            metadata["description"] = activity.Description;

        if (!string.IsNullOrEmpty(activity.Notes))
            metadata["notes"] = activity.Notes;

        if (!string.IsNullOrEmpty(activity.Name))
            metadata["name"] = activity.Name;

        // Source holds the connector for connector-published activities, so EnteredBy round-trips
        // through metadata instead. Mirrors BuildSleepMetadata.
        if (!string.IsNullOrEmpty(activity.EnteredBy))
            metadata[UploadedAppFields.EnteredByKey] = activity.EnteredBy;

        if (!string.IsNullOrEmpty(activity.Intensity))
            metadata["intensity"] = activity.Intensity;

        if (!string.IsNullOrEmpty(activity.DateString))
            metadata["dateString"] = activity.DateString;

        if (!string.IsNullOrEmpty(activity.CreatedAt))
            metadata["createdAt"] = activity.CreatedAt;

        if (!string.IsNullOrEmpty(activity.DistanceUnits))
            metadata["distanceUnits"] = activity.DistanceUnits;

        if (!string.IsNullOrEmpty(activity.EnergyUnits))
            metadata["energyUnits"] = activity.EnergyUnits;

        if (activity.Distance.HasValue)
            metadata["distance"] = activity.Distance.Value;

        if (activity.Energy.HasValue)
            metadata["energy"] = activity.Energy.Value;

        if (activity.Timestamp.HasValue)
            metadata["timestamp"] = activity.Timestamp.Value;

        if (activity.UtcOffset.HasValue)
            metadata["utcOffset"] = activity.UtcOffset.Value;

        if (activity.AdditionalProperties != null && activity.AdditionalProperties.Count > 0)
            metadata["additionalProperties"] = activity.AdditionalProperties;

        return metadata.Count > 0 ? metadata : null;
    }

    /// <summary>
    /// Safely extracts a string value from metadata
    /// </summary>
    private static string? GetMetadataString(Dictionary<string, object> metadata, string key) =>
        metadata.TryGetValue(key, out var value) ? KeptField.LenientString(value) : null;

    /// <summary>
    /// Safely extracts a long value from metadata
    /// </summary>
    private static long? GetMetadataLong(Dictionary<string, object> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value))
            return null;

        return value switch
        {
            long l => l,
            int i => i,
            double d => (long)d,
            System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number =>
                je.GetInt64(),
            string s when long.TryParse(s, out var parsed) => parsed,
            _ => null
        };
    }

    /// <summary>
    /// Safely extracts an int value from metadata
    /// </summary>
    private static int? GetMetadataInt(Dictionary<string, object> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value))
            return null;

        return value switch
        {
            int i => i,
            long l => (int)l,
            double d => (int)d,
            System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number =>
                je.GetInt32(),
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => null
        };
    }

    /// <summary>
    /// Extracts a dictionary from an object (handles JsonElement conversion)
    /// </summary>
    private static Dictionary<string, object>? ExtractDictionary(object value)
    {
        return value switch
        {
            Dictionary<string, object> dict => dict,
            System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Object =>
                System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(je.GetRawText()),
            _ => null
        };
    }

    /// <summary>
    /// Preserves v1 Activity metadata fields on the SleepSession for round-tripping.
    /// </summary>
    private static Dictionary<string, object>? BuildSleepMetadata(Activity activity)
    {
        var metadata = new Dictionary<string, object>();

        if (!string.IsNullOrEmpty(activity.Description))
            metadata["description"] = activity.Description;
        if (!string.IsNullOrEmpty(activity.Notes))
            metadata["notes"] = activity.Notes;
        if (!string.IsNullOrEmpty(activity.Name))
            metadata["name"] = activity.Name;
        if (!string.IsNullOrEmpty(activity.EnteredBy))
            metadata[UploadedAppFields.EnteredByKey] = activity.EnteredBy;
        if (!string.IsNullOrEmpty(activity.Type))
            metadata[SleepActivityTypeKey] = activity.Type;

        return metadata.Count > 0 ? metadata : null;
    }
}
