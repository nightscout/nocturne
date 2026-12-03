using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Tests.Services.Audit;

public class MutationAuditHorizonTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    private static Task<DateTime?> HorizonAsync(int? tenantDays, string? platformDays)
    {
        var tenant = Guid.CreateVersion7();
        var accessor = new Mock<ITenantAccessor>();
        accessor.Setup(a => a.TenantId).Returns(tenant);
        var configs = new Mock<ITenantAuditConfigCache>();
        configs.Setup(c => c.GetConfigAsync(tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantAuditConfig(false, null, tenantDays));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [AuditRetentionPolicy.MutationConfigKey] = platformDays })
            .Build();

        return new MutationAuditHorizon(accessor.Object, configs.Object, configuration, new FakeTimeProvider(Now))
            .CompleteSinceAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_tenant_window_sets_the_horizon() =>
        (await HorizonAsync(2, "30")).Should().Be(Now.UtcDateTime.AddDays(-2));

    [Fact]
    public async Task With_no_tenant_window_the_platform_default_sets_it() =>
        (await HorizonAsync(null, "30")).Should().Be(Now.UtcDateTime.AddDays(-30));

    [Fact]
    public async Task With_no_window_set_anywhere_the_fallback_sets_it() =>
        (await HorizonAsync(null, null)).Should().Be(Now.UtcDateTime.AddDays(-AuditRetentionPolicy.FallbackRetentionDays));

    [Fact]
    public async Task A_log_that_is_never_purged_has_no_horizon() =>
        (await HorizonAsync(null, "0")).Should().BeNull();
}
