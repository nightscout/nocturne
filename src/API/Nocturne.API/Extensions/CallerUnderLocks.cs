using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Authorization;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Scope = Nocturne.Core.Models.Authorization.Scope;

namespace Nocturne.API.Extensions;

/// <summary>
/// Judges a change on what its caller holds under the locks of the change, not on what the request read when it
/// started. An action hands <see cref="MemberCaller"/> to the write, and answers
/// <see cref="CallerAccessLoweredException"/> with <see cref="JudgeAgainAsync"/>.
/// </summary>
/// <remarks>
/// A caller who holds less under the locks has the lower access recorded on the request, and the action runs again
/// from its start on that, so each of its checks and refusals applies as it does to a caller who held no more to begin
/// with. What is recorded only ever shrinks, so the action runs again at most once for each time the caller's access
/// is lowered. The credential itself (its type, its own scopes and limit, its expiry) is not read again: its bounds are
/// in what the request resolved, which the new access is met with.
/// </remarks>
public static class CallerUnderLocks
{
    /// <summary>
    /// The member this request acts for, for a write to read again under its locks; null for a credential held to no
    /// membership (<see cref="HttpContextExtensions.IsCallerMember"/>), whose access is the request's alone.
    /// </summary>
    public static CallerStanding? MemberCaller(this HttpContext context) =>
        context.IsCallerMember() && context.GetAuthContext() is { SubjectId: { } subjectId } auth
            ? new CallerStanding(subjectId, context.Clock(), held => context.StillHolds(auth, held))
            : null;

    /// <summary>The clock of the request's services.</summary>
    public static TimeProvider Clock(this HttpContext context) =>
        context.RequestServices?.GetService<TimeProvider>() ?? TimeProvider.System;

    /// <summary>
    /// The answer to a change stopped by <paramref name="lowered"/>: the challenge a person who is no member gets, the
    /// refusal of a caller without <paramref name="requiredScope"/>, or what <paramref name="action"/> answers now.
    /// </summary>
    /// <param name="requiredScope">The scope the action's own attribute requires; null when it requires none.</param>
    public static async Task<IActionResult> JudgeAgainAsync(
        this ControllerBase controller, CallerAccessLoweredException lowered, string? requiredScope, Func<Task<IActionResult>> action)
    {
        if (!lowered.StillMember)
            return controller.Challenge();

        return requiredScope is not null && !controller.HttpContext.HasScope(requiredScope)
            ? controller.ForbiddenForScope(requiredScope)
            : await action();
    }

    /// <summary>
    /// Whether <paramref name="held"/> still gives everything the request resolved for its caller. When it does not,
    /// what both give is recorded on the request in its place.
    /// </summary>
    private static bool StillHolds(this HttpContext context, AuthContext auth, TenantMembershipFacts held)
    {
        var scopesBefore = context.GetGrantedScopes();
        var ceilingBefore = context.CallerGrantCeiling();

        // Resolved with no credential to bound it, since what it is met with already carries the credential's bounds.
        var heldScopes = MemberScopeResolver.ResolveForMember(held.Access.EffectivePermissions);
        var heldCeiling = GrantCeiling.Of(
            held.Access, held.Direct, heldScopes,
            MemberScopeResolver.IsHistoryClamped(
                auth.CredentialLimitTo24Hours, held.Access.LimitTo24Hours, held.Access.EffectivePermissions, AuthType.SessionCookie),
            AuthType.SessionCookie, new HashSet<string>(), auth.CredentialLimitTo24Hours);

        var ceiling = ceilingBefore is null || heldCeiling is null ? null : ceilingBefore.Within(heldCeiling);
        if (scopesBefore.All(scope => Scope.Satisfies(heldScopes, scope))
            && (ceilingBefore is null || ceiling is not null && ceiling.Covers(ceilingBefore)))
            return true;

        context.SetGrantedScopes(Scope.Common(scopesBefore, heldScopes));
        context.SetGrantCeiling(ceiling);
        return false;
    }
}
