using Microsoft.Extensions.Configuration;
using Nocturne.API.Services.Audit;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.TestDoubles;

internal static class TestAuditHorizon
{
    /// <summary>The horizon of a tenant whose audit log is never purged.</summary>
    public static MutationAuditHorizon NeverPurged() => KeptFor(days: 0, TimeProvider.System);

    /// <param name="days">How many days the audit log is kept, or 0 when it is never purged.</param>
    /// <param name="time">The clock.</param>
    public static MutationAuditHorizon KeptFor(int days, TimeProvider time)
    {
        var configs = new Mock<ITenantAuditConfigCache>();
        configs.Setup(c => c.GetConfigAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantAuditConfig(false, null, null));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [AuditRetentionPolicy.MutationConfigKey] = $"{days}" })
            .Build();
        return new MutationAuditHorizon(SettableTenantAccessor.Resolved(), configs.Object, configuration, time);
    }
}
