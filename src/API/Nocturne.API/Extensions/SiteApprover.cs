using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Extensions;

/// <summary>
/// What a platform administrator may give a person on a site they name, whichever address the request came
/// to. It is read from their own access to that site and never from the request's.
/// </summary>
/// <remarks>
/// <para>
/// The instance key, and a platform access visit to that same site, give anything. An administrator with
/// direct access there gives what a member with that access gives, also when that is less than data. Any
/// other, one a team lets in included, gives data only (<see cref="Scope.IsDataOnly"/>), the rule for a
/// team: who runs a site is for its owner to decide.
/// </para>
/// <para>
/// A visit to one site says nothing about another, so there it counts as the administrator behind it.
/// </para>
/// </remarks>
/// <param name="Ceiling">What they may give.</param>
/// <param name="DataOnly">Whether that is data only because they have no direct access to the site.</param>
/// <param name="Caller">Their membership, for the write to read again under its locks; null when none was judged.</param>
public sealed record SiteApprover(GrantCeiling Ceiling, bool DataOnly, CallerStanding? Caller)
{
    /// <summary>The approver <paramref name="context"/> authenticates, on <paramref name="tenantId"/>.</summary>
    public static async Task<SiteApprover> OnAsync(HttpContext context, Guid tenantId, CancellationToken ct)
    {
        var auth = context.GetAuthContext() ?? AuthContext.Unauthenticated();
        if (auth.AuthType is AuthType.InstanceKey
            || (auth.AuthType is AuthType.PlatformAccess && auth.TenantId == tenantId))
        {
            return new SiteApprover(
                new GrantCeiling(new HashSet<string> { Scope.FullAccess }, AccessEndsAt: null, HistoryClamped: false),
                DataOnly: false, Caller: null);
        }

        var limited = auth.CredentialLimitTo24Hours;
        var held = auth.SubjectId is { } subjectId
            ? await context.RequestServices.GetRequiredService<ITenantMemberService>().GetMembershipFactsAsync(subjectId, tenantId, ct)
            : null;
        if (held is null || GrantCeiling.OfMembership(held, limited) is not { } ceiling)
            return new SiteApprover(new GrantCeiling(Scope.DataPermissions, AccessEndsAt: null, limited), DataOnly: true, Caller: null);

        return new SiteApprover(
            ceiling, DataOnly: false,
            new CallerStanding(
                auth.SubjectId!.Value, context.Clock(),
                now => GrantCeiling.OfMembership(now, limited) is { } left && left.Covers(ceiling)));
    }
}
