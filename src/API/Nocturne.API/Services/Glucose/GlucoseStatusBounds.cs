using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// A place between two glucose values: just before <paramref name="Mgdl"/>, or just after it. A low bound just after a
/// value counts a reading of that value as low, as an alert rule "at most" it does; one just before does not, as "less
/// than" does. For a high bound it is the other way round.
/// </summary>
/// <param name="Mgdl">The number the bound is shown as, in mg/dL.</param>
/// <param name="After">Whether the bound lies after a reading of exactly <paramref name="Mgdl"/>.</param>
public readonly record struct GlucoseStatusBound(double Mgdl, bool After)
{
    public bool IsAbove(double reading) => reading < Mgdl || (After && reading == Mgdl);

    /// <summary>The bound of a rule that compares a reading with <paramref name="mgdl"/> by <paramref name="operator"/>.</summary>
    public static GlucoseStatusBound Of(string @operator, double mgdl) => new(mgdl, After: @operator is "<=" or ">");

    public static GlucoseStatusBound Lower(GlucoseStatusBound a, GlucoseStatusBound b) =>
        (b.Mgdl, b.After).CompareTo((a.Mgdl, a.After)) < 0 ? b : a;

    public static GlucoseStatusBound Higher(GlucoseStatusBound a, GlucoseStatusBound b) => Lower(a, b) == a ? b : a;
}

/// <summary>
/// The bounds a reading is classified between, in order. <see cref="Thresholds"/> is what a client is shown: it does
/// not say which limits are included, so a status is always the one classified here.
/// </summary>
public sealed record GlucoseStatusBounds(
    GlucoseStatusBound UrgentLow, GlucoseStatusBound Low, GlucoseStatusBound High, GlucoseStatusBound UrgentHigh)
{
    public TenantOverviewThresholds Thresholds => new(UrgentLow.Mgdl, Low.Mgdl, High.Mgdl, UrgentHigh.Mgdl);
}
