using Nocturne.API.Helpers;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ChartData.Stages;

/// <summary>
/// Chart data pipeline stage that converts raw fetched domain objects into chart-ready DTOs.
/// Builds glucose series, all marker types, state-span series, basal delivery spans, and tracker markers.
/// </summary>
/// <remarks>
/// <para>
/// Carb markers receive a secondary enrichment pass: foods with a non-zero
/// <c>TimeOffsetMinutes</c> are emitted as additional <see cref="CarbMarkerDto"/> entries
/// offset from the parent <c>CarbIntake.Mills</c>, capped to 20 characters for label display.
/// Base markers (offset == 0) have their label updated from the associated food names.
/// </para>
/// <para>
/// Activity state spans from Exercise, Illness, and Travel categories plus sleep sessions
/// are merged into a single <see cref="ChartDataContext.ActivitySpans"/> list so they share
/// one chart layer.
/// </para>
/// <para>
/// Color assignment for state spans is performed by <see cref="Helpers.ChartColorMapper"/>
/// on the backend so the rendering layer is a pure display layer.
/// </para>
/// </remarks>
/// <seealso cref="IChartDataStage"/>
/// <seealso cref="ChartDataContext"/>
internal sealed class DtoMappingStage(ITreatmentFoodService treatmentFoodService) : IChartDataStage
{
    private const int MarkerLabelLength = 20;

    private static string MarkerLabel(IEnumerable<string> foodNames) =>
        ColumnText.Fit(string.Join(", ", foodNames), MarkerLabelLength);

    public async Task<ChartDataContext> ExecuteAsync(ChartDataContext context, CancellationToken cancellationToken)
    {
        var runs = GlucoseGaps.Mark(context.SensorGlucoseList.OrderBy(r => r.Mills).ToList(), context.SensorGlucoseBefore);
        var glucoseData = ChartDataService.BuildGlucoseData(context.SensorGlucoseList.ToList(), runs);
        var invalidGlucoseData = ChartDataService.BuildGlucoseData(context.InvalidSensorGlucoseList.ToList());

        var bolusMarkers = ChartDataService.BuildBolusMarkers(context.DisplayBoluses.ToList(), context.DisplayTempBasals);
        var carbMarkers = ChartDataService.BuildCarbMarkers(context.DisplayCarbIntakes.ToList(), context.Zone);
        var bgCheckMarkers = ChartDataService.BuildBgCheckMarkers(context.BgCheckList.ToList());
        var deviceEventMarkers = ChartDataService.BuildDeviceEventMarkers(context.DeviceEventList.ToList());

        var carbIntakeIds = context.DisplayCarbIntakes.Select(c => c.Id).Distinct().ToList();
        await ProcessFoodOffsetsAsync(carbMarkers, carbIntakeIds, context.DisplayCarbIntakes.ToList(), cancellationToken);

        var pumpModeSpans = context.StateSpans.TryGetValue(StateSpanCategory.PumpMode, out var pumpModeRaw)
            ? MapStateSpans(pumpModeRaw, StateSpanCategory.PumpMode, span => context.Suspensions.EndOf(span, context.NowMills))
            : [];
        if (context.StateSpans.TryGetValue(StateSpanCategory.LoopSuspension, out var loopSuspensions))
            pumpModeSpans = [.. pumpModeSpans.Concat(MapLoopSuspensions(loopSuspensions, pumpModeSpans)).OrderByDescending(s => s.StartMills)];
        var profileSpans = MapProfileSegments(context.ProfileSegments);
        var overrideSpans = context.StateSpans.TryGetValue(StateSpanCategory.Override, out var overrideRaw)
            ? MapStateSpans(overrideRaw, StateSpanCategory.Override)
            : [];
        var temporaryTargetSpans = context.StateSpans.TryGetValue(StateSpanCategory.TemporaryTarget, out var temporaryTargetRaw)
            ? MapTemporaryTargets(temporaryTargetRaw)
            : [];

        var activitySpans = StateSpanCategories.DrawnActivities
            .Where(context.StateSpans.ContainsKey)
            .SelectMany(category => MapStateSpans(context.StateSpans[category], category, span => span.EndMillsAt(context.NowMills)))
            .ToList();

        // Project sleep sessions into activity spans
        activitySpans.AddRange(MapSleepSessions(context.SleepSessions));

        // Only the spans statistics leave out: DataExclusionTime drops an empty or inverted one.
        var dataExclusionSpans = context.StateSpans.TryGetValue(StateSpanCategory.DataExclusion, out var dataExclusionRaw)
            ? Keyed(MapStateSpans(
                dataExclusionRaw.Where(s => s.EndMills is null || s.EndMills > s.StartMills),
                StateSpanCategory.DataExclusion))
            : [];

        var basalDeliverySpans = ChartDataService.MapBasalDeliverySpans(context.DisplayTempBasals.ToList());
        var lastPumpSyncMills = ChartDataService.LastPumpSyncMills(context.TempBasalList, context.LatestPumpSnapshot);
        var tempBasalSpans = ChartDataService.MapTempBasalSpans(context.DisplayTempBasals.ToList());
        var systemEventMarkers = ChartDataService.MapSystemEvents(context.SystemEvents);
        var basalInjectionMarkers = context.BasalInjectionList
            .Select(bi => new BasalInjectionMarkerDto
            {
                Id = bi.Id.ToString(),
                Time = bi.Mills,
                Units = bi.Units,
                InsulinName = bi.InsulinContext?.InsulinName,
            })
            .ToList();

        var trackerMarkers = ChartDataService.MapTrackerMarkers(
            context.Trackers,
            context.RunningTrackers,
            context.StartTime,
            context.EndTime
        );

        var heartRateSeries = context.HeartRateList
            .Select(hr => new HeartRatePointDto { Time = hr.Mills, Bpm = hr.Bpm })
            .OrderBy(p => p.Time)
            .ToList();

        var stepSeries = context.StepCountList
            .Where(sc => sc.Metric > 0 && !sc.IsPossibleRunningTotal())
            .Select(sc => new StepBubbleDto { Time = sc.Mills, Steps = sc.Metric })
            .OrderBy(p => p.Time)
            .ToList();

        var fluidMarkers = context.FluidIntakeList
            .Where(f => f.VolumeMl > 0)
            .Select(f => new FluidMarkerDto { Time = f.Mills, VolumeMl = f.VolumeMl, DataSource = f.DataSource })
            .OrderBy(p => p.Time)
            .ToList();

        return context with
        {
            GlucoseData = glucoseData,
            InvalidGlucoseData = invalidGlucoseData,
            GlucoseGapLimitMinutes = runs.LimitMinutes,
            BolusMarkers = bolusMarkers,
            CarbMarkers = carbMarkers,
            BgCheckMarkers = bgCheckMarkers,
            DeviceEventMarkers = deviceEventMarkers,
            BasalInjectionMarkers = basalInjectionMarkers,
            PumpModeSpans = pumpModeSpans,
            ProfileSpans = profileSpans,
            OverrideSpans = overrideSpans,
            TemporaryTargetSpans = temporaryTargetSpans,
            ActivitySpans = activitySpans,
            DataExclusionSpans = dataExclusionSpans,
            BasalDeliverySpans = basalDeliverySpans,
            LastPumpSyncMills = lastPumpSyncMills,
            TempBasalSpans = tempBasalSpans,
            SystemEventMarkers = systemEventMarkers,
            TrackerMarkers = trackerMarkers,
            HeartRateSeries = heartRateSeries,
            StepSeries = stepSeries,
            FluidMarkers = fluidMarkers,
        };
    }

    private static List<ChartStateSpanDto> MapStateSpans(
        IEnumerable<StateSpan> spans, StateSpanCategory category, Func<StateSpan, long?>? endOf = null)
    {
        return spans
            .Select(span => new ChartStateSpanDto
            {
                Id = span.Id ?? "",
                Category = category,
                State = (category == StateSpanCategory.Override ? span.GivenName : null) ?? span.State ?? "Unknown",
                StartMills = span.StartMills,
                EndMills = endOf is null ? span.EndMills : endOf(span),
                Color = category switch
                {
                    StateSpanCategory.PumpMode => ChartColorMapper.FromPumpMode(span.State ?? ""),
                    StateSpanCategory.Override => ChartColorMapper.FromOverride(span.State ?? ""),
                    _ when StateSpanCategories.DrawnActivities.Contains(category) => ChartColorMapper.FromActivity(category),
                    _ => ChartColor.MutedForeground,
                },
                Metadata = span.Metadata,
            })
            .ToList();
    }

    /// <summary>
    /// The loop suspensions as the pump-mode lane draws them: the loop off. The lane needs a narrower scope than the
    /// treatments they were uploaded as, so none of a treatment's own fields go with them. AAPS reports a disconnected or
    /// suspended pump in its status and as a treatment, so the time <paramref name="pumpModes"/> draw as such is left out.
    /// </summary>
    private static IEnumerable<ChartStateSpanDto> MapLoopSuspensions(
        IEnumerable<StateSpan> spans, IEnumerable<ChartStateSpanDto> pumpModes)
    {
        var drawn = IntervalSet.Of(pumpModes
            .Where(s => PumpModeLines.ModeOf(s.State) is PumpModeState.Off or PumpModeState.Suspended)
            .Select(s => new MillsInterval(s.StartMills, s.EndMills ?? long.MaxValue)));
        var pieces = new List<ChartStateSpanDto>();
        foreach (var span in spans.Where(s => s.State != nameof(LoopSuspensionState.Running) && s.EndMills != s.StartMills))
        {
            var first = true;
            drawn.ForEachGap(span.StartMills, span.EndMills ?? long.MaxValue, (start, end) =>
            {
                pieces.Add(new ChartStateSpanDto
                {
                    Id = first ? span.Id ?? "" : $"{span.Id}@{start}",
                    Category = StateSpanCategory.LoopSuspension,
                    State = nameof(PumpModeState.Off),
                    StartMills = start,
                    EndMills = end == long.MaxValue ? null : end,
                    Color = ChartColor.PumpModeOff,
                });
                first = false;
            });
        }

        return pieces;
    }

    /// <summary>
    /// Gives each span without an id, as a share is served them, a key the chart can merge two loads by. It is made of
    /// the kind and the end: a clamped share's start moves with its window, so a key that held it would draw one period
    /// twice. Spans alike in both lie inside the longest of them, which is the one kept.
    /// </summary>
    private static List<ChartStateSpanDto> Keyed(List<ChartStateSpanDto> spans) =>
        [.. spans
            .GroupBy(s => s.Id.Length > 0 ? s.Id : $"{s.State}@{s.EndMills}")
            .Select(g =>
            {
                var span = g.MinBy(s => s.StartMills)!;
                span.Id = g.Key;
                return span;
            })];

    /// <summary>
    /// Reads each target's bounds into mg/dL as the profile timeline does
    /// (<see cref="TemporaryTargetUnits.ToMgdl"/>); a target with one bound uses it for both.
    /// </summary>
    private static List<ChartTemporaryTargetDto> MapTemporaryTargets(IEnumerable<StateSpan> spans)
    {
        var targets = new List<ChartTemporaryTargetDto>();
        foreach (var (span, end) in TemporaryTargetRuns.Of(spans))
        {
            var (top, bottom) = TemporaryTargetUnits.ToMgdl(
                (double?)span.Metadata.TryReadDecimal("targetTop"),
                (double?)span.Metadata.TryReadDecimal("targetBottom"),
                span.Metadata.TryReadString("units"));
            if ((bottom ?? top, top ?? bottom) is (double low, double high))
                targets.Add(new ChartTemporaryTargetDto
                {
                    Id = span.Id ?? "",
                    StartMills = span.StartMills,
                    EndMills = end,
                    Low = low,
                    High = high,
                    Reason = span.Metadata.TryReadString("reason"),
                });
        }

        return targets;
    }

    /// <remarks>
    /// One activation can apply over several stretches, as a permanent one does either side of a
    /// temporary one, so each stretch is keyed by its activation and start. Two that touch are one: only
    /// where its schedules come from changed, which is no switch.
    /// </remarks>
    private static List<ChartStateSpanDto> MapProfileSegments(IReadOnlyList<ResolvedProfileSegment> segments)
    {
        var spans = new List<ChartStateSpanDto>();
        ResolvedProfileSegment? previous = null;
        foreach (var segment in segments)
        {
            var activation = segment.Active.Activation;
            if (previous?.EndMills == segment.StartMills && previous.Active.Activation.Id == activation.Id)
                spans[^1].EndMills = segment.EndMills;
            else
                spans.Add(new ChartStateSpanDto
                {
                    Id = $"{activation.Id}:{segment.StartMills}",
                    Category = StateSpanCategory.Profile,
                    State = activation.Phase.ToString(),
                    StartMills = segment.StartMills,
                    EndMills = segment.EndMills,
                    Color = ChartColor.Profile,
                    ProfileActivation = ProfileActivationDto.From(activation),
                });
            previous = segment;
        }

        return spans;
    }

    /// <summary>
    /// Projects sleep sessions into activity-span DTOs so they appear on the chart's activity layer.
    /// Sleep is not a <see cref="StateSpanCategory"/>; each span carries
    /// <see cref="ChartSpanKind.Sleep"/> with a null category so consumers select the sleep icon
    /// and label without inspecting <see cref="ChartStateSpanDto.State"/>.
    /// </summary>
    private static List<ChartStateSpanDto> MapSleepSessions(IEnumerable<SleepSession> sessions)
    {
        return sessions
            .Select(s => new ChartStateSpanDto
            {
                Id = s.Id ?? "",
                Kind = ChartSpanKind.Sleep,
                Category = null,
                State = SleepStateLabel(s.Type),
                StartMills = s.StartMills,
                EndMills = s.EndMills,
                Color = ChartColor.ActivitySleep,
                Metadata = s.Metadata,
            })
            .ToList();
    }

    private static string SleepStateLabel(SleepSessionType type) =>
        type switch
        {
            SleepSessionType.Nap => "Nap",
            SleepSessionType.Rest => "Rest",
            _ => "Sleep",
        };

    private async Task ProcessFoodOffsetsAsync(
        List<CarbMarkerDto> carbMarkers,
        List<Guid> carbIntakeIds,
        List<CarbIntake> displayCarbIntakes,
        CancellationToken cancellationToken
    )
    {
        if (carbIntakeIds.Count == 0)
            return;

        var foods = (
            await treatmentFoodService.GetByCarbIntakeIdsAsync(carbIntakeIds, cancellationToken)
        ).ToList();

        if (foods.Count == 0)
            return;

        var foodsByCarbIntake = foods
            .GroupBy(f => f.CarbIntakeId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var carbIntakeById = displayCarbIntakes.ToDictionary(c => c.Id, c => c);

        foreach (var (carbIntakeId, carbIntakeFoods) in foodsByCarbIntake)
        {
            var offsetFoods = carbIntakeFoods.Where(f => f.TimeOffsetMinutes != 0).ToList();

            if (offsetFoods.Count == 0)
                continue;

            if (!carbIntakeById.TryGetValue(carbIntakeId, out var baseCarbIntake))
                continue;

            var baseMills = baseCarbIntake.Mills;
            var offsetGroups = offsetFoods
                .GroupBy(f => f.TimeOffsetMinutes)
                .Where(g => g.Any(f => !f.CarbsUnknown))
                .ToList();

            foreach (var group in offsetGroups)
            {
                var offsetMs = group.Key * 60 * 1000;
                var offsetTime = baseMills + offsetMs;
                var totalCarbs = group.Sum(f => (double)f.Carbs);
                var labels = group.Where(f => f.FoodName != null).Select(f => f.FoodName!).ToList();
                var label = labels.Count > 0 ? MarkerLabel(labels) : null;

                carbMarkers.Add(
                    new CarbMarkerDto
                    {
                        Time = offsetTime,
                        Carbs = totalCarbs,
                        Label = label,
                        TreatmentId = baseCarbIntake.LegacyId ?? baseCarbIntake.Id.ToString(),
                        RecordId = baseCarbIntake.Id,
                        IsOffset = true,
                    }
                );
            }

            // Update base marker label with base food names
            var baseFoods = carbIntakeFoods.Where(f => f.TimeOffsetMinutes == 0).ToList();
            if (baseFoods.Count > 0)
            {
                var baseLabels = baseFoods
                    .Where(f => f.FoodName != null)
                    .Select(f => f.FoodName!)
                    .ToList();
                if (baseLabels.Count > 0)
                {
                    var baseMarker = carbMarkers.FirstOrDefault(m =>
                        m.RecordId == baseCarbIntake.Id && !m.IsOffset
                    );
                    if (baseMarker != null)
                    {
                        baseMarker.Label = MarkerLabel(baseLabels);
                    }
                }
            }
        }
    }
}
