using Nocturne.API.Models.Responses;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Services.Analytics;

/// <summary>The temporary targets and overrides the person marks as exercise for Loop Analysis.</summary>
public interface IExerciseAdjustmentService
{
    /// <summary>The tenant's <see cref="ExerciseAdjustmentList"/>.</summary>
    Task<ExerciseAdjustmentList> GetAsync(CancellationToken ct = default);

    /// <summary>Replaces the marked identities with <paramref name="marked"/> and returns the list after the save.</summary>
    Task<ExerciseAdjustmentList> SaveAsync(IReadOnlyList<AdjustmentIdentity> marked, CancellationToken ct = default);
}

/// <summary>
/// Lists every temporary target and override identity in the tenant's history from the state spans
/// (<see cref="ExerciseAdjustments.Read"/>), and the override presets of the newest Loop settings that
/// never ran. Trio's override presets are not listed: Trio uploads an override as an Exercise
/// treatment, which is stored as a note, so none of its runs is an override span and every preset
/// would read as never used.
/// </summary>
internal sealed class ExerciseAdjustmentService(
    IExerciseAdjustmentRepository repository,
    IStateSpanRepository stateSpanRepository,
    ITherapySettingsRepository therapySettingsRepository,
    TimeProvider timeProvider) : IExerciseAdjustmentService
{
    public async Task<ExerciseAdjustmentList> GetAsync(CancellationToken ct = default)
    {
        var marked = await repository.GetMarkedAsync(ct);
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var spans = await stateSpanRepository.GetByCategories(
            [StateSpanCategory.TemporaryTarget, StateSpanCategory.Override], cancellationToken: ct);
        var readings = spans.Values
            .SelectMany(list => list)
            .Select(span => ExerciseAdjustments.Read(span, now))
            .OfType<AdjustmentReading>();
        var newest = await therapySettingsRepository.GetNewestDocumentRowAsync(ct);
        return List(ExerciseAdjustments.Uses(readings), newest?.LoopSettings?.OverridePresets ?? [], marked);
    }

    public async Task<ExerciseAdjustmentList> SaveAsync(IReadOnlyList<AdjustmentIdentity> marked, CancellationToken ct = default)
    {
        await repository.SaveMarkedAsync(marked, ct);
        return await GetAsync(ct);
    }

    internal static ExerciseAdjustmentList List(
        IReadOnlyList<AdjustmentUse> uses,
        IEnumerable<LoopOverridePreset> presets,
        IReadOnlyList<AdjustmentIdentity>? marked)
    {
        var markedSet = (marked ?? []).ToHashSet();
        var rows = uses.Select(use => Row(use.Identity, use.LastValues, use)).ToList();
        var listed = rows.Select(r => r.Identity).ToHashSet();

        foreach (var preset in presets.Where(p => !string.IsNullOrWhiteSpace(p.Name)))
        {
            var identity = ExerciseAdjustments.Preset(preset, out var values);
            if (listed.Add(identity))
                rows.Add(Row(identity, values, null));
        }

        foreach (var identity in markedSet.Where(listed.Add))
            rows.Add(Row(identity, identity, null));

        foreach (var row in rows)
            row.Marked = markedSet.Contains(row.Identity);

        return new ExerciseAdjustmentList
        {
            Saved = marked is not null,
            RaisedTargetMgdl = ExerciseAdjustments.RaisedTargetMgdl,
            MarkedTemporaryTargets = markedSet.Count(i => i.Kind == AdjustmentKind.TemporaryTarget),
            MarkedOverrides = markedSet.Count(i => i.Kind == AdjustmentKind.Override),
            Adjustments = rows,
        };
    }

    private static ExerciseAdjustmentRow Row(AdjustmentIdentity identity, AdjustmentIdentity values, AdjustmentUse? use) => new()
    {
        Identity = identity,
        Uses = use?.Uses ?? 0,
        DurationMs = use?.DurationMs ?? 0,
        LastStartMills = use?.LastStartMills,
        TargetLowMgdl = values.TargetLowMgdl,
        TargetHighMgdl = values.TargetHighMgdl,
        InsulinPercent = values.InsulinPercent,
        Suggested = ExerciseAdjustments.IsSuggested(values),
    };
}
