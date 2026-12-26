using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// Enforces per-record OAuth write scopes on the state-span write endpoints.
/// <c>state_spans</c> holds several data categories behind one table and one controller,
/// and the caller chooses which by setting <see cref="StateSpan.Category"/> in the request body,
/// so a single declared controller scope would either under-gate the other three categories or
/// deny the common one. The same shape as <see cref="ActivityWriteScopeGuard"/>: the controller
/// applies this before delegating to the service.
/// </summary>
/// <remarks>
/// The category that matters most here is <see cref="StateSpanCategory.DataExclusion"/>, which
/// marks a window of glucose readings that statistics leave out. It is a glucose-integrity record
/// rather than a treatment annotation, and gating it on the treatments scope would let a
/// treatments-only credential take a hypo out of the statistics.
/// <para>
/// Connector publishing writes state spans through <c>IStateSpanService</c> directly rather than
/// through this controller, so it is not gated here — the same carve-out
/// <see cref="ActivityWriteScopeGuard"/> documents.
/// </para>
/// </remarks>
/// <seealso cref="ShareDataCategories"/>
internal static class StateSpanWriteScopeGuard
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
    public static readonly IReadOnlyDictionary<StateSpanCategory, string> CategoryWriteScopes =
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
    /// Returns the write scope required for <paramref name="category"/>. An unmapped category —
    /// one added to the enum without being classified here, or <see cref="StateSpanCategory.Profile"/>,
    /// which the controller refuses outright — resolves to <see cref="Scope.FullAccess"/> so it fails
    /// closed rather than inheriting whichever scope happened to be listed first.
    /// </summary>
    public static string RequiredWriteScope(StateSpanCategory category) =>
        CategoryWriteScopes.TryGetValue(category, out var scope) ? scope : Scope.FullAccess;

    /// <summary>Every category <paramref name="grantedScopes"/> writes.</summary>
    public static IReadOnlySet<StateSpanCategory> WritableCategories(IReadOnlySet<string> grantedScopes) =>
        Enum.GetValues<StateSpanCategory>().Where(c => Scope.Satisfies(grantedScopes, RequiredWriteScope(c))).ToHashSet();

    /// <summary>
    /// Limits the uploads written until it is disposed to the stored spans
    /// <paramref name="grantedScopes"/> write (<see cref="UploadSpanLimit"/>).
    /// </summary>
    public static IDisposable LimitUploads(IReadOnlySet<string> grantedScopes) =>
        UploadSpanLimit.Open(WritableCategories(grantedScopes));

    /// <summary>
    /// Why an uploaded record was left out in favour of the span of <paramref name="stored"/> its id names, for the
    /// owner. It names no time or value, as whoever may read it need not be allowed to read the span.
    /// </summary>
    public static string KeptReason(StateSpanCategory stored)
    {
        var span = stored switch
        {
            StateSpanCategory.DataExclusion => "a data exclusion",
            StateSpanCategory.PumpMode => "a pump mode",
            StateSpanCategory.Override => "an override",
            StateSpanCategory.PumpConnectivity => "a pump connection status",
            _ => "a time span of another kind",
        };
        return $"The app may not change {span}. It needs the permission {RequiredWriteScope(stored)}. The stored span was kept.";
    }

    /// <summary>
    /// Returns the first write scope the caller is missing across
    /// <paramref name="categories"/>, or <see langword="null"/> when all are satisfied. An update
    /// that moves a span between categories passes both, so the caller needs write access to the
    /// category it is leaving as well as the one it is entering.
    /// </summary>
    /// <param name="grantedScopes">The caller's resolved granted scopes.</param>
    /// <param name="categories">The categories the write touches.</param>
    public static string? FindMissingScope(
        IReadOnlySet<string> grantedScopes,
        params StateSpanCategory[] categories)
    {
        foreach (var scope in categories.Select(RequiredWriteScope).Distinct())
        {
            if (!Scope.Satisfies(grantedScopes, scope))
                return scope;
        }

        return null;
    }
}
