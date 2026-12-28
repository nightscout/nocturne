namespace Nocturne.Core.Models.Authorization;

/// <summary>The write scopes over <c>state_spans</c>, which holds several data categories in one table.</summary>
public static class StateSpanCategoryScopes
{
    /// <summary>
    /// The write scope each state-span category belongs to. Chosen from the category the record's
    /// content belongs to, matching what the equivalent V1/V3 endpoint requires:
    /// <list type="bullet">
    /// <item><see cref="StateSpanCategory.PumpMode"/> and
    /// <see cref="StateSpanCategory.PumpConnectivity"/> describe the pump, so they are the devices
    /// category — the same category <c>ReservoirReportsController</c> and the pump-snapshot
    /// surface use.</item>
    /// <item><see cref="StateSpanCategory.DataExclusion"/> marks glucose readings, so it is the
    /// glucose category.</item>
    /// <item><see cref="StateSpanCategory.Override"/>, <see cref="StateSpanCategory.Exercise"/>,
    /// <see cref="StateSpanCategory.Illness"/>, <see cref="StateSpanCategory.Travel"/>,
    /// <see cref="StateSpanCategory.TemporaryTarget"/> and <see cref="StateSpanCategory.LoopSuspension"/> are the decomposed form of the legacy
    /// treatment events, which V1 <c>ActivityController</c> and V3 <c>TreatmentsController</c>
    /// both gate on the treatments scope. <see cref="StateSpanCategory.Motion"/> is a V1 activity
    /// too.</item>
    /// </list>
    /// </summary>
    public static readonly IReadOnlyDictionary<StateSpanCategory, string> WriteScopes =
        new Dictionary<StateSpanCategory, string>
        {
            [StateSpanCategory.PumpMode] = Scope.DevicesReadWrite,
            [StateSpanCategory.PumpConnectivity] = Scope.DevicesReadWrite,
            [StateSpanCategory.DataExclusion] = Scope.GlucoseReadWrite,
            [StateSpanCategory.Override] = Scope.TreatmentsReadWrite,
            [StateSpanCategory.Exercise] = Scope.TreatmentsReadWrite,
            [StateSpanCategory.Illness] = Scope.TreatmentsReadWrite,
            [StateSpanCategory.Travel] = Scope.TreatmentsReadWrite,
            [StateSpanCategory.TemporaryTarget] = Scope.TreatmentsReadWrite,
            [StateSpanCategory.Motion] = Scope.TreatmentsReadWrite,
            [StateSpanCategory.LoopSuspension] = Scope.TreatmentsReadWrite,
        };

    /// <summary>
    /// Whether spans of the two categories are written with one scope. Two categories without a write scope
    /// of their own share none.
    /// </summary>
    public static bool ShareAWriteScope(StateSpanCategory one, StateSpanCategory other) =>
        one == other || (WriteScopes.TryGetValue(one, out var scope) && scope == WriteScopes.GetValueOrDefault(other));
}
