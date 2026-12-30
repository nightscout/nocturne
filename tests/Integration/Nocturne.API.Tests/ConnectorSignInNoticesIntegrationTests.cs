using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Controllers.V4.DevOnly;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class ConnectorSignInNoticesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly ConnectorNoticeName CareLink = new("CareLink", "MiniMed CareLink");

    [Fact]
    public async Task ANotice_IsSentOnce_StaysDismissed_AndEndsInItsOwnTenantOnly()
    {
        var mine = await SeedTenantAsync();
        var other = await SeedTenantAsync();
        foreach (var tenant in new[] { mine, other })
            await InTenantAsync(tenant, async services =>
            {
                await services.GetRequiredService<IConnectorConfigurationRepository>()
                    .SetActiveAsync("carelink", true, null, default);
                await SendAsync(services);
                await SendAsync(services);
            });
        (await ActiveAsync(mine)).Should().ContainSingle().Which.UserId.Should().Be(mine.OwnerId.ToString());

        await InTenantAsync(mine, async services =>
        {
            await services.GetRequiredService<IInAppNotificationRepository>()
                .ArchiveAsync((await ActiveAsync(mine)).Single().Id, NotificationArchiveReason.Dismissed);
            await SendAsync(services);
        });
        (await ActiveAsync(mine)).Should().BeEmpty();

        await InTenantAsync(mine, async services =>
        {
            await Notices.EndAsync(services, CareLink, default);
            await SendAsync(services);
        });
        (await ActiveAsync(mine)).Should().ContainSingle("the sign-in worked between the two");

        await InTenantAsync(mine, services => Notices.EndAsync(services, CareLink, default));
        (await ActiveAsync(mine)).Should().BeEmpty();
        (await ActiveAsync(other)).Should().ContainSingle();
    }

    private IConnectorSignInNotices Notices => Fixture.Services.GetRequiredService<IConnectorSignInNotices>();

    private Task SendAsync(IServiceProvider services) =>
        Notices.SendAsync(services, CareLink, DateTimeOffset.UtcNow.AddMinutes(1), default);

    private async Task<IReadOnlyList<InAppNotification>> ActiveAsync((Guid Id, string Slug, Guid OwnerId) tenant)
    {
        IReadOnlyList<InAppNotification> active = [];
        await InTenantAsync(tenant, async services => active = await services
            .GetRequiredService<IInAppNotificationRepository>().GetEveryonesActiveBySourceAsync(ConnectorSignInNotices.Source));
        return active;
    }

    private async Task InTenantAsync((Guid Id, string Slug, Guid OwnerId) tenant, Func<IServiceProvider, Task> work)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(tenant.Id, tenant.Slug, tenant.Slug, true, IsDemo: false), "test:sign-in-notice");
        await work(scope.ServiceProvider);
    }

    private async Task<(Guid Id, string Slug, Guid OwnerId)> SeedTenantAsync()
    {
        using var apex = Fixture.CreateApexClient();
        var slug = $"signin{Random.Shared.Next(1_000_000)}";
        using var response = await apex.PostAsJsonAsync(
            "/api/v4/dev-only/admin/seed-tenant", new DevSeedTenantRequest(slug, "Sign-in notice", $"{slug}-owner"));
        response.EnsureSuccessStatusCode();
        var seeded = (await response.Content.ReadFromJsonAsync<DevSeedTenantResponse>())!;
        return (seeded.TenantId, slug, seeded.SubjectId);
    }
}
