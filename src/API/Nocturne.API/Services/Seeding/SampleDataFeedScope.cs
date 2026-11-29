using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Services.Seeding;

/// <summary>
/// Which tenants <see cref="SampleDataLiveFeedService"/> carries on: the tenants a dev stack seeded when
/// <see cref="SampleDataLiveFeed.EnabledKey"/> is set, and the demo clinic's people always. A person exists only once
/// the demo service has provisioned the clinic, which it does whether or not the API is told demo mode is on: the hosted
/// platform runs the demo beside real tenants with it off. The demo host is never fed here, since the demo service
/// streams its realtime data.
/// </summary>
/// <param name="SampleTenants">Whether a tenant that is not a demo tenant is fed.</param>
public sealed record SampleDataFeedScope(bool SampleTenants)
{
    public static SampleDataFeedScope From(IConfiguration configuration) =>
        new(configuration.GetValue<bool>(SampleDataLiveFeed.EnabledKey));

    public bool Admits(TenantRecord tenant) => tenant.IsDemo
        ? tenant.DemoConfig?.Kind == DemoTenantKind.Person
        : SampleTenants;
}
