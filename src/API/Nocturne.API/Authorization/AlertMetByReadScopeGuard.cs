using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// What met an alert's conditions (<see cref="AlertMetPoint"/>), as the caller's read scopes allow: the
/// alerts scope that admits a caller to an alert's history or replay does not by itself show a glucose
/// value, the carbohydrate the loop asked for, or the profile's target, which a limit and its offset give.
/// </summary>
internal static class AlertMetByReadScopeGuard
{
    /// <summary>
    /// The points of <paramref name="points"/> whose read scope is in <paramref name="grantedScopes"/>, each
    /// without a limit from the target when the therapy scope is not, or null when none is left.
    /// </summary>
    public static IReadOnlyList<AlertMetPoint>? Redact(
        IReadOnlyList<AlertMetPoint>? points, IReadOnlySet<string> grantedScopes)
    {
        var seesTarget = Scope.Satisfies(grantedScopes, Scope.TherapyRead);
        var visible = points?
            .Where(point => Scope.Satisfies(grantedScopes, ScopeOf(point.Kind)))
            .Select(point => seesTarget || point.LimitFact is null or AlertLimitFact.LatestGlucose
                ? point
                : point with { Limit = null, LimitFact = null, LimitOffset = null })
            .ToList();
        return visible is { Count: > 0 } ? visible : null;
    }

    private static string ScopeOf(AlertConditionType kind) =>
        kind == AlertConditionType.CarbsRequired ? Scope.TreatmentsRead : Scope.GlucoseRead;
}
