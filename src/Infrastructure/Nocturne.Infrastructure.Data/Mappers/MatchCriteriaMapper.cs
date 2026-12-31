using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>
/// Builds each record type's <see cref="MatchCriteria"/> from its entity.
/// <para>
/// Both deduplication passes resolve criteria here: the repositories when handing freshly
/// inserted rows to <c>DeduplicateBatchAsync</c>, and <c>LinkedRecordTypes</c> when reloading
/// stored rows for the merge and reconcile passes. The two passes compare the tolerances against
/// each other, so a value defined separately per pass makes them disagree about which records are
/// the same event rather than merely drift out of style.
/// </para>
/// </summary>
public static class MatchCriteriaMapper
{
    /// <summary>
    /// Glucose agreement window. Wide enough to absorb a source that stores mmol/L to one decimal
    /// (a convert-and-round trip moves a mg/dL value by up to ~0.9), and no wider: consecutive CGM
    /// readings genuinely differ by a few mg/dL, so a larger window merges distinct readings.
    /// </summary>
    private const double GlucoseTolerance = 1.0;

    /// <summary>Criteria for a sensor glucose reading.</summary>
    public static MatchCriteria From(SensorGlucoseEntity entity) =>
        new() { GlucoseValue = entity.Mgdl, GlucoseTolerance = GlucoseTolerance };

    /// <summary>Criteria for a finger-stick glucose check.</summary>
    public static MatchCriteria From(BGCheckEntity entity) =>
        new() { GlucoseValue = entity.Glucose, GlucoseTolerance = GlucoseTolerance };

    /// <summary>Criteria for a bolus.</summary>
    public static MatchCriteria From(BolusEntity entity)
    {
        var givenByLoop = IsGivenAtOnceByLoop(entity);
        return new()
        {
            Insulin = entity.Insulin,
            InsulinTolerance = PumpStep.Size,
            RepeatableAt = givenByLoop || RepeatsEvents(entity.DataSource) ? entity.Timestamp.ToMills() : null,
            RepeatableIn = SourceOf(entity.DataSource),
            RepeatableChanged = entity.EditedFields?.Any(field => field is nameof(Bolus.Timestamp) or nameof(Bolus.Insulin)) == true,
            RepeatableWhileDelivered = givenByLoop,
            SyncIdentifier = givenByLoop ? entity.SyncIdentifier : null,
            PumpRecordId = givenByLoop ? entity.PumpRecordId : null,
        };
    }

    /// <summary>
    /// Whether Loop uploaded a dose its pump gave at once. Old versions of Loop uploaded one dose again under a time a few
    /// seconds later. Of another app or a person's entry it is not known that a pump gave the dose, and a pen can give two
    /// equal ones that are entered together; Loop gives such an entry a sync identifier.
    /// </summary>
    private static bool IsGivenAtOnceByLoop(BolusEntity entity) =>
        !RepeatsEvents(entity.DataSource)
        && entity.BolusType is null or nameof(Core.Models.V4.BolusType.Normal)
        && (string.Equals(entity.DataSource, DataSources.Loop, StringComparison.OrdinalIgnoreCase)
            || entity.Device?.StartsWith(UploadedAppFields.LoopEnteredBy, StringComparison.OrdinalIgnoreCase) == true);

    private static string SourceOf(string? dataSource) => dataSource ?? DeduplicationInput.UnknownDataSource;

    /// <summary>
    /// Whether <paramref name="dataSource"/> can hold one dose or carb entry several times: Tidepool keeps a record for
    /// each app that uploads it, with the same time and amount, and imports some carbs as two food records.
    /// Times are compared as they are stored, to the millisecond.
    /// </summary>
    internal static bool RepeatsEvents(string? dataSource) =>
        string.Equals(dataSource, DataSources.TidepoolConnector, StringComparison.OrdinalIgnoreCase);

    /// <summary>Criteria for a carb intake.</summary>
    public static MatchCriteria From(CarbIntakeEntity entity) =>
        new()
        {
            Carbs = entity.Carbs,
            CarbsTolerance = DuplicateMatchingWindow.CarbsTolerance,
            RepeatableAt = RepeatsEvents(entity.DataSource) ? entity.Timestamp.ToMills() : null,
            RepeatableIn = SourceOf(entity.DataSource),
            RepeatableChanged = entity.EditedFields?.Any(field => field is nameof(CarbIntake.Timestamp) or nameof(CarbIntake.Carbs)) == true,
        };

    /// <summary>
    /// Criteria for a bolus calculation. A correction-only calculation carries no carb input and is
    /// reported as zero; <c>DuplicateMatching.CriteriaMatch</c> refuses to wide-match those.
    /// </summary>
    public static MatchCriteria From(BolusCalculationEntity entity) =>
        new() { Carbs = entity.CarbInput ?? 0, CarbsTolerance = DuplicateMatchingWindow.CarbsTolerance };

    /// <summary>Criteria for a device event.</summary>
    public static MatchCriteria From(DeviceEventEntity entity) =>
        new()
        {
            EventType = entity.EventType,
            Inferred = DeviceEventPrecedence.IsInferred(entity.IsInferred, entity.DataSource),
            LatestPossibleMills = entity.LatestPossibleMills,
        };

    /// <summary>
    /// Criteria for a temp basal. Duration is derived from the interval rather than stored, and only
    /// the exact comparison reads it.
    /// </summary>
    public static MatchCriteria From(TempBasalEntity entity) =>
        new()
        {
            Rate = entity.Rate,
            RateTolerance = PumpStep.Size,
            Duration = entity.EndTimestamp.HasValue
                ? entity.EndTimestamp.Value - entity.Timestamp
                : null
        };

    /// <summary>
    /// Criteria for a state span. An unrecognised category yields a null
    /// <see cref="MatchCriteria.Category"/> rather than throwing. The state of an override or temporary
    /// target span does not name its preset, so those carry their metadata for
    /// <see cref="StateSpanMetadataExtensions.IsSamePresetAs"/>; a switch between two presets is two spans.
    /// </summary>
    public static MatchCriteria From(StateSpanEntity entity)
    {
        StateSpanCategory? category = StateSpanMapper.TryParseCategory(entity.Category, out var parsed) ? parsed : null;
        return new()
        {
            Category = category,
            State = category is StateSpanCategory.LoopSuspension ? LoopSuspensionState(entity) : entity.State,
            Metadata = category is StateSpanCategory.Override or StateSpanCategory.TemporaryTarget
                ? MapperHelpers.DeserializeJson<Dictionary<string, object>>(entity.MetadataJson)
                : null
        };
    }

    /// <summary>
    /// The state with the running mode it was uploaded with, since one state holds several: a pump disconnected moments
    /// after its loop was suspended is a second change, not a copy of the first.
    /// </summary>
    private static string LoopSuspensionState(StateSpanEntity entity) =>
        $"{entity.State}:{MapperHelpers.DeserializeJson<Dictionary<string, object>>(entity.MetadataJson).TryReadString(OfflineMarkers.ModeKey)}";

    /// <summary>
    /// Criteria for a note. Whitespace runs collapse so a copy re-wrapped by another source still
    /// matches; any other difference in the text is a different note.
    /// </summary>
    public static MatchCriteria From(NoteEntity entity) =>
        new() { Text = string.Join(' ', entity.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) };
}
