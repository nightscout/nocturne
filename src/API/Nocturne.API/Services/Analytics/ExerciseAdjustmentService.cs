using Nocturne.API.Models.Responses;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Services.Analytics;

/// <summary>The temporary targets and overrides the person marks as exercise, or opts out, for Loop Analysis.</summary>
public interface IExerciseAdjustmentService
{
    /// <summary>
    /// The tenant's <see cref="ExerciseAdjustmentList"/>, with the presets that never ran, which only the
    /// Loop settings hold, when <paramref name="withUnusedPresets"/>.
    /// </summary>
    Task<ExerciseAdjustmentList> GetAsync(bool withUnusedPresets, CancellationToken ct = default);

    /// <summary>
    /// Replaces both lists of marks with <paramref name="marks"/> and returns the list after the save, as
    /// <see cref="GetAsync"/> does.
    /// </summary>
    Task<ExerciseAdjustmentList> SaveAsync(ExerciseMarks marks, bool withUnusedPresets, CancellationToken ct = default);
}

/// <summary>
/// Lists every temporary target and override identity in the tenant's history from the state spans
/// (<see cref="ExerciseAdjustments.ReadAll"/>), and the override presets of the newest Loop settings that
/// never ran. A Trio override preset is listed once it has run, because Trio uploads each run as an
/// Exercise treatment that is stored as an override span; Trio's presets themselves are not uploaded,
/// so one that never ran is not listed.
/// </summary>
internal sealed class ExerciseAdjustmentService(
    IExerciseAdjustmentRepository repository,
    IStateSpanRepository stateSpanRepository,
    ITherapySettingsRepository therapySettingsRepository,
    TimeProvider timeProvider) : IExerciseAdjustmentService
{
    public async Task<ExerciseAdjustmentList> GetAsync(bool withUnusedPresets, CancellationToken ct = default)
    {
        var marks = await repository.GetAsync(ct);
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var spans = await stateSpanRepository.GetByCategories(
            [StateSpanCategory.TemporaryTarget, StateSpanCategory.Override], cancellationToken: ct);
        var readings = ExerciseAdjustments.ReadAll(spans.Values.SelectMany(list => list), now);
        var newest = withUnusedPresets ? await therapySettingsRepository.GetNewestDocumentRowAsync(ct) : null;
        return List(ExerciseAdjustments.Uses(readings), newest?.LoopSettings?.OverridePresets ?? [], marks);
    }

    public async Task<ExerciseAdjustmentList> SaveAsync(ExerciseMarks marks, bool withUnusedPresets, CancellationToken ct = default)
    {
        await repository.SaveAsync(marks, ct);
        return await GetAsync(withUnusedPresets, ct);
    }

    internal static ExerciseAdjustmentList List(
        IReadOnlyList<AdjustmentUse> uses,
        IEnumerable<LoopOverridePreset> presets,
        ExerciseMarks? saved)
    {
        var marks = saved ?? ExerciseMarks.None;
        var rows = uses.Select(use => Row(use.Identity, use.LastValues, use)).ToList();
        var listed = rows.Select(r => r.Identity).ToHashSet();

        foreach (var preset in presets.Where(p => !string.IsNullOrWhiteSpace(p?.Name)))
        {
            var identity = ExerciseAdjustments.Preset(preset, out var values);
            if (listed.Add(identity))
                rows.Add(Row(identity, values, null));
        }

        foreach (var identity in marks.Marked.Concat(marks.NotExercise).Where(listed.Add))
            rows.Add(Row(identity, identity, null));

        foreach (var row in rows)
        {
            row.Marked = marks.Marked.Contains(row.Identity);
            row.NotExercise = marks.NotExercise.Contains(row.Identity);
            row.NamedLikeExercise = ExerciseAdjustments.NamedLikeExercise(row.Identity);
            row.CountsAsExercise = ExerciseAdjustments.CountsAsExercise(row.Identity, marks);
        }

        return new ExerciseAdjustmentList
        {
            Saved = saved is not null,
            RaisedTargetMgdl = ExerciseAdjustments.RaisedTargetMgdl,
            MarkedTemporaryTargets = marks.Marked.Count(i => i.Kind == AdjustmentKind.TemporaryTarget),
            MarkedOverrides = marks.Marked.Count(i => i.Kind == AdjustmentKind.Override),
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
        Suggested = ExerciseAdjustments.IsSuggested(identity, values),
    };
}
