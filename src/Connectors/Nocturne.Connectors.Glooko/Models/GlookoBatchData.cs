using Nocturne.Connectors.Core.Utilities;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.Connectors.Glooko.Models;

public class GlookoBatchData
{
    [JsonPropertyName("foods")] public GlookoFood[]? Foods { get; set; }

    [JsonPropertyName("scheduledBasals")] public GlookoBasal[]? ScheduledBasals { get; set; }

    [JsonPropertyName("normalBoluses")] public GlookoBolus[]? NormalBoluses { get; set; }

    [JsonPropertyName("readings")] public GlookoCgmReading[]? Readings { get; set; }

    [JsonPropertyName("meterReadings")] public GlookoMeterReading[]? MeterReadings { get; set; }

    [JsonPropertyName("suspendBasals")] public GlookoSuspendBasal[]? SuspendBasals { get; set; }

    [JsonPropertyName("temporaryBasals")] public GlookoTempBasal[]? TempBasals { get; set; }

    /// <summary>
    /// The numbers of the foods without a guid as the store settles them, or null to number them by this answer alone.
    /// </summary>
    [JsonIgnore] public GlookoFoodNumbers? FoodNumbers { get; set; }
}

public class GlookoFood : GlookoStampedRecord
{
    [JsonPropertyName("timestamp")] public string Timestamp { get; set; } = string.Empty;

    [JsonPropertyName("pumpTimestamp")] public string PumpTimestamp { get; set; } = string.Empty;

    [JsonPropertyName("carbs")] public double? Carbs { get; set; }

    [JsonPropertyName("carbohydrateGrams")]
    public double? CarbohydrateGrams { get; set; }

    [JsonPropertyName("description")] public string Description { get; set; } = string.Empty;

    // -- Rich food data from v2/foods API ---------------------------------

    [JsonPropertyName("guid")] public string? Guid { get; set; }

    [JsonPropertyName("name")] public string? Name { get; set; }

    [JsonPropertyName("fat")] public double? Fat { get; set; }

    [JsonPropertyName("protein")] public double? Protein { get; set; }

    [JsonPropertyName("calories")] public double? Calories { get; set; }

    [JsonPropertyName("servingQuantity")] public double? ServingQuantity { get; set; }

    [JsonPropertyName("servingUnit")] public string? ServingUnit { get; set; }

    [JsonPropertyName("numberOfServings")] public double? NumberOfServings { get; set; }

    [JsonPropertyName("imageUrl")] public string? ImageUrl { get; set; }

    [JsonPropertyName("brand")] public string? Brand { get; set; }

    [JsonPropertyName("source")] public string? Source { get; set; }

    [JsonPropertyName("locale")] public string? Locale { get; set; }

    [JsonPropertyName("mealGuid")] public string? MealGuid { get; set; }

    [JsonPropertyName("externalId")] public string? ExternalId { get; set; }

    [JsonPropertyName("softDeleted")] public bool? SoftDeleted { get; set; }

    [JsonPropertyName("favoriteGuid")] public string? FavoriteGuid { get; set; }

    [JsonPropertyName("manuallyEnteredText")]
    public JsonElement? ManuallyEnteredText { get; set; }
}

/// <summary>What the three V2 basal feeds share.</summary>
public interface IGlookoV2Span
{
    /// <summary>The general time of the start, a wall clock stamped as UTC (<see cref="Mappers.GlookoTimeMapper.BasalTimes"/>).</summary>
    string Timestamp { get; }

    /// <summary>The start on the clock of the pump, where the record has one.</summary>
    string? PumpTimestamp { get; }

    string? Guid { get; }

    /// <summary>In seconds; 0 or null when the end is not known.</summary>
    int? Duration { get; }

    /// <summary>Whether Glooko deleted the record, so its insulin does not count.</summary>
    bool? SoftDeleted { get; }

    /// <summary>The offset of the pump's clock from UTC, where the feed has one.</summary>
    string? PumpTimestampUtcOffset => null;
}

public class GlookoBasal : IGlookoV2Span
{
    [JsonPropertyName("guid")] public string? Guid { get; set; }

    [JsonPropertyName("timestamp")] public string Timestamp { get; set; } = string.Empty;

    [JsonPropertyName("pumpTimestamp"), JsonConverter(typeof(StringOrMissingConverter))]
    public string? PumpTimestamp { get; set; }

    /// <summary>The rate in U/h, null when it is absent or cannot be read.</summary>
    [JsonPropertyName("rate")]
    [JsonConverter(typeof(UnreadableAsNaNConverter))]
    public double? Rate { get; set => (field, RateIsUnread) = (ReportedBasalRate.Known(value), value is not null && ReportedBasalRate.Known(value) is null); }

    /// <summary>Whether Glooko sent a rate that cannot be read, and not none.</summary>
    [JsonIgnore]
    public bool RateIsUnread { get; private set; }

    [JsonPropertyName("duration")] public int? Duration { get; set; }

    [JsonPropertyName("startTime")] public int? StartTime { get; set; }

    [JsonPropertyName("pumpTimestampUtcOffset")]
    public string? PumpTimestampUtcOffset { get; set; }

    [JsonPropertyName("softDeleted")] public bool? SoftDeleted { get; set; }
}

public class GlookoBolus
{
    [JsonPropertyName("pumpTimestamp")] public string PumpTimestamp { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")] public string Timestamp { get; set; } = string.Empty;

    [JsonPropertyName("insulinDelivered")] public double? InsulinDelivered { get; set; }

    [JsonPropertyName("carbsInput")] public double CarbsInput { get; set; }

    [JsonPropertyName("deliveredUnits")] public double DeliveredUnits { get; set; }

    [JsonPropertyName("programmedUnits")] public double ProgrammedUnits { get; set; }

    /// <summary>Real-UTC upload time, present on SSV2 pages.</summary>
    [JsonPropertyName("syncTimestamp")] public string? SyncTimestamp { get; set; }

    [JsonPropertyName("softDeleted")] public bool SoftDeleted { get; set; }
}

public class GlookoCgmReading
{
    [JsonPropertyName("display_time")] public string Timestamp { get; set; } = string.Empty;

    /// <summary>
    /// Glucose value in mg/dL × 100 (integer encoding for 2-decimal precision).
    /// Must be divided by 100 to get actual mg/dL.
    /// </summary>
    [JsonPropertyName("bg_value")] public double Value { get; set; }

    [JsonPropertyName("trend")] public string? Trend { get; set; }

    [JsonPropertyName("guid")] public string? Guid { get; set; }

    [JsonPropertyName("soft_deleted")] public bool? SoftDeleted { get; set; }
}

public class GlookoSuspendBasal : IGlookoV2Span
{
    [JsonPropertyName("guid")] public string? Guid { get; set; }

    [JsonPropertyName("timestamp")] public string Timestamp { get; set; } = string.Empty;

    [JsonPropertyName("pumpTimestamp"), JsonConverter(typeof(StringOrMissingConverter))]
    public string? PumpTimestamp { get; set; }

    [JsonPropertyName("duration")] public int? Duration { get; set; }

    [JsonPropertyName("suspendReason")] public string? SuspendReason { get; set; }

    [JsonPropertyName("softDeleted")] public bool? SoftDeleted { get; set; }
}

public class GlookoTempBasal : IGlookoV2Span
{
    [JsonPropertyName("guid")] public string? Guid { get; set; }

    [JsonPropertyName("timestamp")] public string Timestamp { get; set; } = string.Empty;

    [JsonPropertyName("pumpTimestamp"), JsonConverter(typeof(StringOrMissingConverter))]
    public string? PumpTimestamp { get; set; }

    /// <summary>The rate in U/h, null when it is absent or cannot be read.</summary>
    [JsonPropertyName("rate")]
    [JsonConverter(typeof(UnreadableAsNaNConverter))]
    public double? Rate { get; set => (field, RateIsUnread) = (ReportedBasalRate.Known(value), value is not null && ReportedBasalRate.Known(value) is null); }

    /// <summary>Whether Glooko sent a rate that cannot be read, and not none.</summary>
    [JsonIgnore]
    public bool RateIsUnread { get; private set; }

    [JsonPropertyName("duration")] public int? Duration { get; set; }

    [JsonPropertyName("percent")] public int? Percent { get; set; }

    [JsonPropertyName("tempBasalType")] public string? TempBasalType { get; set; }

    [JsonPropertyName("softDeleted")] public bool? SoftDeleted { get; set; }
}

public class GlookoMeterReading
{
    [JsonPropertyName("timestamp")] public string Timestamp { get; set; } = string.Empty;

    /// <summary>
    /// Glucose value in mg/dL × 100 (integer encoding for 2-decimal precision).
    /// Must be divided by 100 to get actual mg/dL.
    /// </summary>
    [JsonPropertyName("value")] public double Value { get; set; }

    [JsonPropertyName("meterUnits")] public string? MeterUnits { get; set; }

    [JsonPropertyName("meterMealTag")] public int? MeterMealTag { get; set; }

    [JsonPropertyName("guid")] public string? Guid { get; set; }

    [JsonPropertyName("softDeleted")] public bool? SoftDeleted { get; set; }

    [JsonPropertyName("meterGuid")] public string? MeterGuid { get; set; }
}
