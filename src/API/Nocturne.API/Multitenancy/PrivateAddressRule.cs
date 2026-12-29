using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.API.Multitenancy;

/// <summary>
/// Permits an address that is not publicly routable to a flow whose <see cref="PrivateAddressPermit"/> covers
/// it, and to every flow while the server has one site, whose owner runs the
/// server. A demo site does not count, as in <see cref="Services.Auth.InstanceStanding.IsOnlyTenantAsync"/>.
/// </summary>
public sealed class PrivateAddressRule(IServiceScopeFactory scopes, TimeProvider time) : IPrivateAddressRule
{
    /// <summary>How long a count of the sites is used, so a sync does not count them for each request.</summary>
    internal static readonly TimeSpan CountLifetime = TimeSpan.FromMinutes(1);

    private sealed record Count(bool OneSite, DateTimeOffset At);

    private volatile Count? _count;

    /// <inheritdoc />
    public async ValueTask<bool> PermitsAsync(Uri target, CancellationToken ct) =>
        PrivateAddressPermit.Covers(target) || await HasOneSiteAsync(ct);

    private async ValueTask<bool> HasOneSiteAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_count is { } counted && now - counted.At < CountLifetime)
            return counted.OneSite;

        await using var scope = TenantJobScope.Open(scopes, tenant: null, "private-address-rule");
        try
        {
            var sites = await scope.ServiceProvider.GetRequiredService<ITenantRepository>().ListNonDemoAsync(2, ct);
            var oneSite = sites.Count <= 1;
            _count = new Count(oneSite, now);
            return oneSite;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            throw new HttpRequestException("The sites of this server could not be counted.", ex);
        }
    }
}
