using System.Globalization;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles.Resolvers;

/// <summary>
/// Cuts a window at every profile span and every stored schedule version inside it, reading the
/// versions through <see cref="ProfileVersionCache"/>, as every profile resolver reads them.
/// </summary>
internal sealed class ProfileHistoryService : IProfileHistoryService
{
    private const int ValueDigits = 4;

    private readonly IActiveProfileResolver _activeProfile;
    private readonly IProfileActivationResolver _activations;
    private readonly IBasalScheduleRepository _basal;
    private readonly ICarbRatioScheduleRepository _carbRatio;
    private readonly ISensitivityScheduleRepository _sensitivity;
    private readonly ITargetRangeScheduleRepository _targetRange;
    private readonly ITherapySettingsRepository _therapySettings;
    private readonly IPatientRecordRepository _patientRecords;
    private readonly ProfileVersionCache _versions;
    private readonly IApsSnapshotRepository _apsSnapshots;
    private readonly IStateSpanRepository _stateSpans;

    public ProfileHistoryService(
        IActiveProfileResolver activeProfile,
        IProfileActivationResolver activations,
        IBasalScheduleRepository basal,
        ICarbRatioScheduleRepository carbRatio,
        ISensitivityScheduleRepository sensitivity,
        ITargetRangeScheduleRepository targetRange,
        ITherapySettingsRepository therapySettings,
        IPatientRecordRepository patientRecords,
        ProfileVersionCache versions,
        IApsSnapshotRepository apsSnapshots,
        IStateSpanRepository stateSpans)
    {
        _activeProfile = activeProfile;
        _activations = activations;
        _basal = basal;
        _carbRatio = carbRatio;
        _sensitivity = sensitivity;
        _targetRange = targetRange;
        _therapySettings = therapySettings;
        _patientRecords = patientRecords;
        _versions = versions;
        _apsSnapshots = apsSnapshots;
        _stateSpans = stateSpans;
    }

    /// <summary>A time of day and the value, or the low and high, a schedule holds from it.</summary>
    private readonly record struct Timed(int Seconds, double Value, double? High);

    /// <summary>
    /// A stretch one profile span reads one version of every schedule over.
    /// </summary>
    /// <param name="StartMills">The first Unix millisecond of the stretch.</param>
    /// <param name="EndMills">The Unix millisecond the stretch stops before.</param>
    /// <param name="ProfileName">The store the stretch reads.</param>
    /// <param name="Pending">The percentage and timeshift still to apply to the entries.</param>
    /// <param name="Reported">The percentage and timeshift the activation names, applied already or not; null when it changes nothing.</param>
    /// <param name="Timezone">The timezone its schedules are written in; null when the version names none.</param>
    /// <param name="Basal">The basal entries, before the percentage and timeshift.</param>
    /// <param name="Sensitivity">The sensitivity entries, before the percentage and timeshift.</param>
    /// <param name="CarbRatio">The carb ratio entries, before the percentage and timeshift.</param>
    /// <param name="Targets">The target entries, before the timeshift.</param>
    private sealed record Piece(
        long StartMills,
        long EndMills,
        string ProfileName,
        CircadianAdjustment? Pending,
        CircadianAdjustment? Reported,
        string? Timezone,
        List<Timed> Basal,
        List<Timed> Sensitivity,
        List<Timed> CarbRatio,
        List<Timed> Targets);

    public async Task<ProfileHistory> GetHistoryAsync(long fromMs, long toMs, CancellationToken ct = default)
    {
        if (toMs <= fromMs)
            return new ProfileHistory();

        var versions = new List<(ProfileVersion Version, string Key)>();
        foreach (var piece in await PiecesAsync(fromMs, toMs, ct))
        {
            var version = ToVersion(piece);
            var key = KeyOf(version);
            if (versions.Count > 0 && string.Equals(versions[^1].Key, key, StringComparison.Ordinal))
                versions[^1].Version.EndMills = version.EndMills;
            else
                versions.Add((version, key));
        }

        var startedAt = (await _activations.GetRangeAsync(fromMs, toMs, ct))
            .Select(s => s.Active.Activation)
            .DistinctBy(a => a.Id)
            .ToLookup(a => a.Mills);

        var history = new ProfileHistory { Versions = [.. versions.Select(v => v.Version)] };
        foreach (var (before, after) in history.Versions.Zip(history.Versions.Skip(1)))
        {
            history.Changes.Add(new ProfileChange
            {
                Mills = after.StartMills,
                PreviousProfileName = before.ProfileName,
                ProfileName = after.ProfileName,
                PreviousPercentage = before.Percentage,
                Percentage = after.Percentage,
                PreviousTimeshiftHours = before.TimeshiftHours,
                TimeshiftHours = after.TimeshiftHours,
                Activation = startedAt[after.StartMills].FirstOrDefault() is { } activation
                    ? ProfileActivationDto.From(activation)
                    : null,
                Attributes =
                [
                    .. new[]
                    {
                        Diff(ProfileAttribute.Basal, before.Basal, after.Basal),
                        Diff(ProfileAttribute.Sensitivity, before.Sensitivity, after.Sensitivity),
                        Diff(ProfileAttribute.CarbRatio, before.CarbRatio, after.CarbRatio),
                        Diff(ProfileAttribute.TargetRange, before.Targets, after.Targets),
                    }.OfType<ProfileAttributeChange>(),
                ],
            });
        }

        return history;
    }

    public async Task<ProfileLanes> GetLanesAsync(
        long fromMs, long toMs, bool loop, bool temporaryTargets, CancellationToken ct = default)
    {
        if (toMs <= fromMs)
            return new ProfileLanes();

        var pieces = await PiecesAsync(fromMs, toMs, ct);
        var lanes = new ProfileLanes
        {
            Basal = Steps(pieces, p => p.Basal, pct => pct),
            Sensitivity = Steps(pieces, p => p.Sensitivity, Inverse),
            CarbRatio = Steps(pieces, p => p.CarbRatio, Inverse),
            Targets = Steps(pieces, p => p.Targets, _ => 100),
        };

        var from = DateTimeOffset.FromUnixTimeMilliseconds(fromMs).UtcDateTime;
        var to = DateTimeOffset.FromUnixTimeMilliseconds(toMs).UtcDateTime;

        if (loop)
            lanes.Loop = await LoopPointsAsync(lanes.Sensitivity, fromMs, toMs, from, to, ct);
        if (temporaryTargets)
            lanes.TemporaryTargets = await TemporaryTargetsAsync(fromMs, toMs, from, to, ct);

        return lanes;
    }

    private async Task<List<ProfileLoopPoint>> LoopPointsAsync(
        List<ProfileLaneStep> sensitivity, long fromMs, long toMs, DateTime from, DateTime to, CancellationToken ct)
    {
        var points = new List<ProfileLoopPoint>();
        var step = 0;
        foreach (var cycle in await _apsSnapshots.GetLoopCyclesAsync(from, to, ct))
        {
            if (cycle.Mills < fromMs || cycle.Mills >= toMs || cycle.SensitivityRatio is not > 0)
                continue;
            while (step < sensitivity.Count && sensitivity[step].EndMills <= cycle.Mills)
                step++;
            if (step >= sensitivity.Count || sensitivity[step].StartMills > cycle.Mills)
                continue;

            points.Add(new ProfileLoopPoint
            {
                Mills = cycle.Mills,
                SensitivityRatio = cycle.SensitivityRatio.Value,
                Sensitivity = ScaledRounding.Round(sensitivity[step].Value / cycle.SensitivityRatio.Value, ValueDigits),
                StartsRun = points.Count > 0 && cycle.Mills - points[^1].Mills > LoopHealthCalculator.LoopGapMs,
            });
        }

        return points;
    }

    private async Task<List<ProfileLaneStep>> TemporaryTargetsAsync(
        long fromMs, long toMs, DateTime from, DateTime to, CancellationToken ct)
    {
        var targets = new List<ProfileLaneStep>();
        var spans = await _stateSpans.GetByCategories([StateSpanCategory.TemporaryTarget], from, to, ct);
        foreach (var (span, ranTo) in TemporaryTargetRuns.Of(spans[StateSpanCategory.TemporaryTarget]))
        {
            var (top, bottom) = TemporaryTargetUnits.ToMgdl(
                (double?)span.Metadata.TryReadDecimal("targetTop"),
                (double?)span.Metadata.TryReadDecimal("targetBottom"),
                span.Metadata.TryReadString("units"));
            var start = Math.Max(span.StartMills, fromMs);
            var end = Math.Min(ranTo ?? toMs, toMs);
            if ((bottom ?? top, top ?? bottom) is (double low, double high) && end > start)
                targets.Add(new ProfileLaneStep { StartMills = start, EndMills = end, Value = low, High = high });
        }

        return targets;
    }

    /// <summary>The percentage to scale a sensitivity or carb ratio by: the inverse of the basal's.</summary>
    private static double Inverse(double percentage) => ScheduleShift.Inverse(100, percentage);

    private async Task<List<Piece>> PiecesAsync(long fromMs, long toMs, CancellationToken ct)
    {
        // Sequential: see INocturneDbContextFactory.
        var patientTimezone = await _versions.GetPatientTimezoneAsync(_patientRecords, ct);
        var spans = await _activeProfile.GetProfileSpansForRangeAsync(fromMs, toMs, ct);
        var settings = await _versions.GetVersionsByProfileAsync(_therapySettings, spans, ct);
        var stored = spans.Where(s => s.Schedules is null).ToList();
        var basalVersions = await _versions.GetVersionsByProfileAsync(_basal, stored, ct);
        var sensitivityVersions = await _versions.GetVersionsByProfileAsync(_sensitivity, stored, ct);
        var carbRatioVersions = await _versions.GetVersionsByProfileAsync(_carbRatio, stored, ct);
        var targetVersions = await _versions.GetVersionsByProfileAsync(_targetRange, stored, ct);

        var pieces = new List<Piece>();
        foreach (var span in spans)
        {
            var end = span.EndMills ?? toMs;
            var reported = Meaningful(span.Adjustment ?? span.AppliedAdjustment);
            var pending = Meaningful(span.Adjustment);

            var basal = Over(span, toMs, basalVersions, r => r.Entries, s => s.Basal);
            var sensitivity = Over(span, toMs, sensitivityVersions, r => r.Entries, s => s.Sensitivity);
            var carbRatio = Over(span, toMs, carbRatioVersions, r => r.Entries, s => s.CarbRatio);
            var targets = Over(span, toMs, targetVersions, r => r.Entries, s => s.Targets);
            var zones = ActiveSchedule.TimezonesOver(
                patientTimezone, span.Schedules?.Timezone,
                settings[span.ProfileName], span.StartMills, end).ToList();

            var starts = basal.Select(s => s.StartMills)
                .Concat(sensitivity.Select(s => s.StartMills))
                .Concat(carbRatio.Select(s => s.StartMills))
                .Concat(targets.Select(s => s.StartMills))
                .Concat(zones.Select(z => z.StartMills))
                .Distinct()
                .Order()
                .ToList();
            foreach (var (start, next) in starts.Zip(starts.Skip(1).Append(end)))
            {
                pieces.Add(new Piece(
                    start, next, span.ProfileName, pending, reported,
                    zones.Last(z => z.StartMills <= start).TimeZoneId,
                    Values(At(basal, start)), Values(At(sensitivity, start)), Values(At(carbRatio, start)), Ranges(At(targets, start))));
            }
        }

        return pieces;
    }

    private static List<EntrySlice<TEntry>> Over<TRecord, TEntry>(
        ProfileSpan span,
        long toMs,
        Dictionary<string, TRecord[]> versions,
        Func<TRecord, List<TEntry>> storedEntries,
        Func<ProfileActivationSnapshot, List<TEntry>?> snapshotEntries)
        where TRecord : class, IV4Record =>
        [.. ActiveSchedule.EntriesOver(span, toMs, versions.GetValueOrDefault(span.ProfileName) ?? [], storedEntries, snapshotEntries)];

    private static List<TEntry>? At<TEntry>(List<EntrySlice<TEntry>> slices, long mills) =>
        slices.LastOrDefault(s => s.StartMills <= mills).Entries;

    private static CircadianAdjustment? Meaningful(CircadianAdjustment? adjustment) =>
        adjustment is null or { Percentage: 100, TimeshiftMs: 0 } ? null : adjustment;

    private static List<Timed> Values(List<ScheduleEntry>? entries) =>
        Ordered(entries?.Select(e => new Timed(ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time), e.Value, null)));

    private static List<Timed> Ranges(List<TargetRangeEntry>? entries) =>
        Ordered(entries?.Select(e => new Timed(ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time), e.Low, e.High)));

    /// <summary>One entry per time of day in order, from midnight, as <see cref="ScheduleEntryTime.TryEntryAt"/> reads them.</summary>
    private static List<Timed> Ordered(IEnumerable<Timed>? entries)
    {
        var listed = entries?.ToList() ?? [];
        return ScheduleEntryTime.TryEntryAt(listed, 0, e => e.Seconds, out var midnight)
            ?
            [
                midnight with { Seconds = 0 },
                .. listed.Where(e => e.Seconds != 0).GroupBy(e => e.Seconds).Select(g => g.Last()).OrderBy(e => e.Seconds),
            ]
            : [];
    }

    private static ProfileVersion ToVersion(Piece piece)
    {
        var percentage = piece.Pending?.Percentage ?? 100;
        return new ProfileVersion
        {
            StartMills = piece.StartMills,
            EndMills = piece.EndMills,
            ProfileName = ProfileDisplayName.Of(piece.ProfileName),
            Percentage = piece.Reported?.Percentage,
            TimeshiftHours = piece.Reported?.TimeshiftMs / (double)TimeSpan.MillisecondsPerHour,
            Timezone = piece.Timezone,
            Basal = AsInForce(piece.Basal, v => ScheduleShift.Basal(v, percentage), percentage, piece.Pending),
            Sensitivity = AsInForce(piece.Sensitivity, v => ScheduleShift.Inverse(v, percentage), percentage, piece.Pending),
            CarbRatio = AsInForce(piece.CarbRatio, v => ScheduleShift.Inverse(v, percentage), percentage, piece.Pending),
            Targets = AsInForce(piece.Targets, v => v, 100, piece.Pending),
        };
    }

    /// <summary>
    /// <paramref name="entries"/> as a day reads them once scaled and shifted: starting at midnight, each
    /// entry at the local time it takes effect.
    /// </summary>
    /// <param name="entries">The schedule's entries as <see cref="Ordered"/> gives them.</param>
    /// <param name="scale">Scales a value by the activation's percentage.</param>
    /// <param name="percentage">The activation's percentage; at 100 the values are kept as stored.</param>
    /// <param name="adjustment">The adjustment whose timeshift moves them.</param>
    private static List<ProfileHistoryEntry> AsInForce(
        List<Timed> entries, Func<double, double> scale, double percentage, CircadianAdjustment? adjustment)
    {
        if (entries.Count == 0)
            return [];

        var shifted = ActiveSchedule.Shifted(entries, adjustment, e => e.Seconds, (e, start) => e with { Seconds = start });

        return
        [
            .. shifted.Select(e => new ProfileHistoryEntry
            {
                TimeAsSeconds = e.Seconds,
                Value = percentage == 100 ? e.Value : ScaledRounding.Round(scale(e.Value), ValueDigits),
                High = e.High,
            }),
        ];
    }

    private static string KeyOf(ProfileVersion version)
    {
        static string Entries(List<ProfileHistoryEntry> entries) => string.Join(
            ';',
            entries.Select(e => string.Create(CultureInfo.InvariantCulture, $"{e.TimeAsSeconds}={e.Value:R}-{e.High:R}")));

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{version.ProfileName}|{version.Percentage:R}|{version.TimeshiftHours:R}|{version.Timezone}|{Entries(version.Basal)}|{Entries(version.Sensitivity)}|{Entries(version.CarbRatio)}|{Entries(version.Targets)}");
    }

    /// <summary>The rows of a schedule that differs between two versions, or null when it reads the same at every time of day.</summary>
    private static ProfileAttributeChange? Diff(
        ProfileAttribute attribute, List<ProfileHistoryEntry> before, List<ProfileHistoryEntry> after)
    {
        // Both lists are in order of time (AsInForce), so one walk over them reads every row.
        static ProfileHistoryEntry? At(List<ProfileHistoryEntry> entries, int seconds, ref int next)
        {
            while (next < entries.Count && entries[next].TimeAsSeconds <= seconds)
                next++;
            return next == 0 ? null : entries[next - 1];
        }

        int nextBefore = 0, nextAfter = 0;
        var rows = before.Concat(after)
            .Select(e => e.TimeAsSeconds)
            .Distinct()
            .Order()
            .Select(seconds =>
            {
                var was = At(before, seconds, ref nextBefore);
                var now = At(after, seconds, ref nextAfter);
                return new ProfileChangeRow
                {
                    TimeAsSeconds = seconds,
                    Before = was?.Value,
                    After = now?.Value,
                    BeforeHigh = was?.High,
                    AfterHigh = now?.High,
                    Changed = was?.Value != now?.Value || was?.High != now?.High,
                };
            })
            .ToList();

        return rows.Any(r => r.Changed) ? new ProfileAttributeChange { Attribute = attribute, Rows = rows } : null;
    }

    /// <param name="pieces">The window's pieces, in order.</param>
    /// <param name="entriesOf">Reads the schedule the lane draws from a piece.</param>
    /// <param name="scale">Turns the activation's percentage into the one the lane's values are scaled by.</param>
    private static List<ProfileLaneStep> Steps(
        List<Piece> pieces, Func<Piece, List<Timed>> entriesOf, Func<double, double> scale)
    {
        var steps = new List<ProfileLaneStep>();
        foreach (var piece in pieces)
        {
            var entries = entriesOf(piece);
            if (entries.Count == 0)
                continue;

            var percentage = scale(piece.Pending?.Percentage ?? 100);
            var lows = Segments(piece, entries.Select(e => (e.Seconds, e.Value)), percentage);
            var highs = entries[0].High is null
                ? null
                : Segments(piece, entries.Select(e => (e.Seconds, e.High ?? e.Value)), percentage);

            for (var i = 0; i < lows.Count; i++)
            {
                var value = percentage == 100 ? lows[i].UnitsPerHour : ScaledRounding.Round(lows[i].UnitsPerHour, ValueDigits);
                var high = highs?[i].UnitsPerHour;
                if (steps.Count > 0 && steps[^1] is { } last
                    && last.EndMills == lows[i].StartMills && last.Value == value && last.High == high)
                {
                    last.EndMills = lows[i].EndMills;
                    continue;
                }

                steps.Add(new ProfileLaneStep
                {
                    StartMills = lows[i].StartMills,
                    EndMills = lows[i].EndMills,
                    Value = value,
                    High = high,
                });
            }
        }

        return steps;
    }

    /// <summary>
    /// A schedule over a piece in real time, cut as <see cref="BasalCalculator"/> cuts a basal schedule:
    /// the same entry times give the same cuts whatever the values.
    /// </summary>
    private static List<BasalSegment> Segments(Piece piece, IEnumerable<(int Seconds, double Value)> entries, double percentage) =>
    [
        .. BasalCalculator.BuildSegments(
            new BasalWindow(piece.StartMills, piece.EndMills),
            [
                ActiveSchedule.AssignmentOf(
                    piece.ProfileName,
                    new ZoneSlice(piece.StartMills, piece.EndMills, piece.Timezone),
                    [.. entries.Select(e => new ScheduleEntry { TimeAsSeconds = e.Seconds, Value = e.Value })],
                    new CircadianAdjustment(percentage, piece.Pending?.TimeshiftMs ?? 0)),
            ]),
    ];
}
