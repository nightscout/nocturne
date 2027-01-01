using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// Default <see cref="IErroneousReadingsService"/>: reads the canonical stream, invalid readings
/// included, the sensor-error and marked spans, the notes and the finger sticks, and hands them to
/// <see cref="ErroneousReadingEpisodes"/>, with the patient's zone to cut the days in, the one the
/// page cuts the report's window in.
/// </summary>
public class ErroneousReadingsService(
    ISensorGlucoseRepository sensorGlucoseRepository,
    IStateSpanService stateSpanService,
    INoteRepository noteRepository,
    IMeterGlucoseRepository meterGlucoseRepository,
    IBGCheckRepository bgCheckRepository,
    TenantClockResolver tenantClock,
    TimeProvider time) : IErroneousReadingsService
{
    public async Task<ErroneousReadingsReport> GetAsync(
        DateTime from, DateTime to, ErroneousReadingsCategories categories, CancellationToken ct = default)
    {
        var openTask = ReadIf(categories.Glucose, () => stateSpanService.GetStateSpansAsync(
            StateSpanCategory.DataExclusion,
            active: true, count: int.MaxValue, descending: false, cancellationToken: ct));
        var reportTask = BuildAsync(from, to, categories, ct);
        await Task.WhenAll(openTask, reportTask);

        var report = await reportTask;
        report.OpenExclusions = [.. (await openTask).Where(s => s.LeavesOutEveryLaterReading()).Select(ToOpenExclusion)];
        return report;
    }

    private static OpenDataExclusion ToOpenExclusion(StateSpan span) => new()
    {
        Id = span.Id ?? "",
        StartMills = span.StartMills,
        State = Enum.TryParse<DataExclusionState>(span.State, out var state) && Enum.IsDefined(state) ? state : null,
        CopiedFromRemote = span.Source == DataSources.NocturneRemoteConnector,
    };

    private async Task<ErroneousReadingsReport> BuildAsync(
        DateTime from, DateTime to, ErroneousReadingsCategories categories, CancellationToken ct)
    {
        var fromUtc = from.AsUtc();
        var toUtc = to.AsUtc();
        // Finger sticks just outside the window still speak for an episode at its edge.
        var context = TimeSpan.FromMinutes(ErroneousReadingEpisodes.MeterMinutes);

        var glucoseTask = ReadIf(categories.Glucose, () => sensorGlucoseRepository.GetAsync(
            fromUtc, toUtc, device: null, source: null, limit: int.MaxValue, descending: false, ct: ct,
            streams: GlucoseStreams.Canonical));
        var spansTask = ReadIf(categories.Glucose, () => stateSpanService.GetStateSpansAsync(
            StateSpanCategory.DataExclusion,
            from: fromUtc, to: toUtc, count: int.MaxValue, descending: false, cancellationToken: ct));
        var notesTask = ReadIf(categories.Notes, () => noteRepository.GetAsync(
            fromUtc, toUtc, device: null, source: null, limit: int.MaxValue, descending: false, ct: ct));
        var metersTask = ReadIf(categories.Glucose, () => meterGlucoseRepository.GetAsync(
            fromUtc - context, toUtc + context, device: null, source: null, limit: int.MaxValue, descending: false, ct: ct));
        var checksTask = ReadIf(categories.Glucose, () => bgCheckRepository.GetAsync(
            fromUtc - context, toUtc + context, device: null, source: null, limit: int.MaxValue, descending: false, ct: ct));

        var clockTask = tenantClock.ResolveAsync(ct);

        await Task.WhenAll(glucoseTask, spansTask, notesTask, metersTask, checksTask, clockTask);

        // An uploader may send one finger stick both ways (xDrip's as meter glucose and a BG check).
        var fingerSticks = (await metersTask)
            .Select(m => new ErroneousEpisodeMeterReading { Mills = m.Mills, Mgdl = m.Mgdl })
            .Concat((await checksTask)
                .Where(c => c.GlucoseType != GlucoseType.Sensor)
                .Select(c => new ErroneousEpisodeMeterReading { Mills = c.Mills, Mgdl = c.Mgdl }))
            .Where(m => GlucoseStatistics.IsReading(m.Mgdl))
            .DistinctBy(m => m.Mills);

        var report = ErroneousReadingEpisodes.Build(
            fromUtc.ToMills(), toUtc.ToMills(), [.. await glucoseTask], await spansTask, await notesTask, fingerSticks,
            (await clockTask).Zone, time.GetUtcNow().ToUnixTimeMilliseconds());
        report.ReadingsIncluded = categories.Glucose;
        report.NotesIncluded = categories.Notes;
        return report;
    }

    public async Task<ErroneousReadingsDay> GetDayAsync(
        DateOnly? date, ErroneousReadingsCategories categories, CancellationToken ct = default)
    {
        var zone = (await tenantClock.ResolveAsync(ct)).Zone ?? TimeZoneInfo.Utc;
        var day = date ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);
        var empty = ErroneousReadingEpisodes.EmptyDay(day, zone);
        var report = await BuildAsync(
            empty.FromMills.ToUtcDateTime(), empty.ToMills.ToUtcDateTime(), categories, ct);
        return report.Days.SingleOrDefault(d => d.Date == empty.Date) ?? empty;
    }

    private static async Task<IEnumerable<T>> ReadIf<T>(bool allowed, Func<Task<IEnumerable<T>>> read) =>
        allowed ? await read() : [];
}
