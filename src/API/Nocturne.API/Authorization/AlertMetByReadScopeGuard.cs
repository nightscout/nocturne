using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// What met an alert's conditions (<see cref="AlertMetPoint"/>), as the caller's read scopes allow: the
/// alerts scope that admits a caller to an alert's history or replay does not by itself show a glucose
/// value or the carbohydrate the loop asked for.
/// </summary>
internal static class AlertMetByReadScopeGuard
{
    /// <summary>The points of <paramref name="points"/> whose read scope is in <paramref name="grantedScopes"/>, or null when none is left.</summary>
    public static IReadOnlyList<AlertMetPoint>? Redact(
        IReadOnlyList<AlertMetPoint>? points, IReadOnlySet<string> grantedScopes)
    {
        var visible = points?.Where(point => Scope.Satisfies(grantedScopes, ScopeOf(point.Kind))).ToList();
        return visible is { Count: > 0 } ? visible : null;
    }

    private static string ScopeOf(AlertConditionType kind) =>
        kind == AlertConditionType.CarbsRequired ? Scope.TreatmentsRead : Scope.GlucoseRead;
}
