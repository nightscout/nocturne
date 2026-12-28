using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

internal sealed partial class LoopAnalysisService
{
    public async Task<RecurringEventsReport> GetRecurringEventsAsync(
        LoopAnalysisFilter filter, TimeZoneInfo zone, bool siteChanges, CancellationToken ct = default)
    {
        var (primary, comparison, names) = await ForRangesAsync(
            filter,
            range => LoadRecurringEventsAsync(range, zone, siteChanges, filter, ct),
            (loaded, range, isPrimary) =>
            {
                var mask = RecurringEventsCalculator.Readable(
                    Mask(filter, range, zone, loaded.Sources), filter.HistoryVisibleFrom?.ToMills());
                var mealAnnouncement = MealAnnouncement.Profile(
                    loaded.Series.Carbs, loaded.Series.Insulin.Doses, loaded.Inputs.RiseAnchors, mask.Analysed);
                return RecurringEventsCalculator.Calculate(
                    loaded.Inputs, mask, range.From, range.To, mealAnnouncement, listOccurrences: isPrimary);
            });
        return new RecurringEventsReport { Primary = primary, Comparison = comparison, ProfileNames = names };
    }

    internal static LoggedCarbs LoggedMealEntry(CarbIntake entry)
    {
        // Trio sends zero for macros left blank.
        var uploader = KeptField.String(entry.AdditionalProperties, UploadedAppFields.EnteredByKey);
        var trio = string.Equals(uploader, "Trio", StringComparison.OrdinalIgnoreCase);
        double? Reported(double? grams) => trio && grams == 0 ? null : grams;
        return new LoggedCarbs(entry.Mills, entry.Carbs, Reported(entry.FatGrams), Reported(entry.ProteinGrams));
    }

    private sealed record RecurringEventsLoaded(RecurringEventsInputs Inputs, DailyProfileInputs Series, LoopAnalysisMaskSources Sources) : ILoaded;

    /// <summary>
    /// The Daily profile's reads over <paramref name="range"/> widened by
    /// <see cref="RecurringEventsCalculator.HistoryLookbackMs"/> before it and <see cref="RecurringEventsCalculator.LookaheadMs"/>
    /// after it, and with <paramref name="siteChanges"/> the site changes from
    /// <see cref="RecurringEventsCalculator.LookbackMs"/> before it, and
    /// <see cref="EventAnchors.SensorSessionMergeMs"/> further, so a change's first record is the one kept.
    /// </summary>
    private async Task<RecurringEventsLoaded> LoadRecurringEventsAsync(
        Window range, TimeZoneInfo zone, bool siteChanges, LoopAnalysisFilter filter, CancellationToken ct)
    {
        var padded = new Window(range.From - RecurringEventsCalculator.HistoryLookbackMs, range.To + RecurringEventsCalculator.LookaheadMs);
        var deviceTask = siteChanges
            ? deviceEventRepository.GetAsync(
                (range.From - RecurringEventsCalculator.LookbackMs - EventAnchors.SensorSessionMergeMs).ToUtcDateTime(),
                range.To.ToUtcDateTime(), null, null, int.MaxValue, descending: false, ct: ct)
            : Task.FromResult(Enumerable.Empty<Core.Models.V4.DeviceEvent>());
        var loaded = await LoadDailyProfileAsync(padded, zone, filter, ct);
        var changes = DeviceChanges.Of(LegacyConsumableKind.Site, await deviceTask);

        return new RecurringEventsLoaded(
            RecurringEventsInputs.Of(
                loaded.Inputs,
                loaded.Sources,
                loaded.CarbIntakes.Select(LoggedMealEntry),
                changes,
                filter.Now.ToMills()),
            loaded.Inputs,
            loaded.Sources);
    }
}
