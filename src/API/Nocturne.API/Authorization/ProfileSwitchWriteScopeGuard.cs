using Nocturne.API.Extensions;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Authorization;

/// <summary>
/// Asks <see cref="Scope.TherapyReadWrite"/> of a legacy treatment write that stores, changes or deletes a
/// profile switch, as <see cref="Controllers.V4.Profiles.ProfileActivationsController"/> asks it: the switch
/// decides which basal rates, ratios and targets are in force. Every other treatment needs the treatments
/// scope of its endpoint alone.
/// </summary>
/// <remarks>
/// NIGHTSCOUT-COMPAT: Nightscout's <c>careportal</c> and <c>api</c> roles write switches with
/// <c>api:treatments:*</c>. An imported token keeps that as <see cref="Scope.TreatmentsReadWrite"/>, so a
/// token made or imported (<see cref="OwnToken"/>) for somebody who may write switches is not asked for more.
/// A member, their own token, and an app that was granted scopes on the consent page, are.
/// </remarks>
internal static class ProfileSwitchWriteScopeGuard
{
    /// <summary>
    /// The scope the caller is missing to write <paramref name="written"/> over what is stored under their ids or
    /// <paramref name="ids"/>, or to delete that, or <see langword="null"/> when it may. For
    /// <paramref name="create"/> see <see cref="ITreatmentService.ReachesAProfileSwitchAsync"/>.
    /// </summary>
    /// <remarks>
    /// <paramref name="written"/> are the treatments as <see cref="IDocumentProcessingService"/> leaves them, since
    /// it can make a switch of another text.
    /// </remarks>
    public static async Task<string?> FindMissingScopeAsync(
        HttpContext httpContext,
        ITreatmentService treatments,
        IReadOnlyCollection<Treatment> written,
        IReadOnlyCollection<string> ids,
        bool create,
        CancellationToken cancellationToken)
    {
        if (Scope.Satisfies(WriteScopesOf(httpContext), Scope.TherapyReadWrite))
            return null;

        return written.Any(EffectiveProfileSwitch.IsAnySwitch)
            || await treatments.ReachesAProfileSwitchAsync(written, [.. ids], create, cancellationToken)
            ? Scope.TherapyReadWrite
            : null;
    }

    /// <summary>Why a treatment of a mixed upload was not stored, for the answer and the rejected uploads.</summary>
    public const string RefusalReason =
        "This is a profile switch, or it replaces one, and the sender has no permission to change therapy settings.";

    /// <summary>
    /// Those of <paramref name="uploaded"/>, which <see cref="FindMissingScopeAsync"/> refused as one upload, that
    /// the caller may not write. The others can be stored.
    /// </summary>
    public static async Task<IReadOnlySet<Treatment>> RefusedAsync(
        ITreatmentService treatments, IReadOnlyList<Treatment> uploaded, CancellationToken cancellationToken)
    {
        var refused = new HashSet<Treatment>(uploaded.Where(EffectiveProfileSwitch.IsAnySwitch), ReferenceEqualityComparer.Instance);
        await AddThoseReachingASwitchAsync([.. uploaded.Where(t => !refused.Contains(t))]);
        return refused;

        // Halves the list, so an upload of a year of history is not asked about one treatment at a time.
        async Task AddThoseReachingASwitchAsync(Treatment[] rest)
        {
            if (rest.Length == 0 || !await treatments.ReachesAProfileSwitchAsync(rest, [], create: true, cancellationToken))
                return;

            if (rest.Length == 1)
            {
                refused.Add(rest[0]);
                return;
            }

            await AddThoseReachingASwitchAsync(rest[..(rest.Length / 2)]);
            await AddThoseReachingASwitchAsync(rest[(rest.Length / 2)..]);
        }
    }

    /// <summary>
    /// The caller's scopes, with <see cref="Scope.TherapyReadWrite"/> for the profile switches of a token
    /// this guard lets write them.
    /// </summary>
    public static IReadOnlySet<string> WriteScopesOf(HttpContext httpContext)
    {
        var granted = httpContext.GetGrantedScopes();
        return Scope.Satisfies(granted, Scope.TreatmentsReadWrite)
            && OwnToken.Is(httpContext.GetAuthContext())
            && CredentialHolder.Holds(httpContext, Scope.TherapyReadWrite)
            ? new HashSet<string>(granted) { Scope.TherapyReadWrite }
            : granted;
    }
}
