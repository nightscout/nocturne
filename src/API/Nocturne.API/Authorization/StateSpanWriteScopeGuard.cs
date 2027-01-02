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
    /// <inheritdoc cref="StateSpanCategoryScopes.WriteScopes"/>
    public static IReadOnlyDictionary<StateSpanCategory, string> CategoryWriteScopes => StateSpanCategoryScopes.WriteScopes;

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
    /// Why an uploaded record was left out in favour of the span of <paramref name="stored"/> its id names
    /// (<see cref="Core.Contracts.Repositories.StateSpanUpsert.Kept"/>), for the owner. It names no time or value, as
    /// whoever may read it need not be allowed to read the span.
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
        return $"The time span of this record is now stored as {span}, and an upload cannot change that. The stored span was kept.";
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
