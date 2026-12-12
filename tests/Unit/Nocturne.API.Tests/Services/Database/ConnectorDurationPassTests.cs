using Microsoft.EntityFrameworkCore.Storage;
using Nocturne.API.Services.Database;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Logging;
using Npgsql;

namespace Nocturne.API.Tests.Services.Database;

[Trait("Category", "Unit")]
public class ConnectorDurationPassTests
{
    [Fact]
    public async Task ATenantTheDatabaseFailsFor_IsReportedAndTheRestAreStillTried()
    {
        var unreachable = Guid.NewGuid();
        var retried = Guid.NewGuid();
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(r => r.ListIdsAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync([unreachable, retried]);
        var contexts = new Mock<INocturneDbContextFactory>();
        contexts.Setup(f => f.CreateForTenantAsync(unreachable, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("database unavailable"));
        contexts.Setup(f => f.CreateForTenantAsync(retried, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RetryLimitExceededException("the database stayed unreachable", new TimeoutException()));
        var logger = new ListLogger();

        var summary = await ConnectorDurationPass.RunAsync(tenants.Object, contexts.Object, logger, CancellationToken.None);

        (summary.TenantsChecked, summary.Rows).Should().Be((2, 0));
        summary.FailedTenants.Should().Equal(unreachable, retried);
        logger.Errors.Should().SatisfyRespectively(
            first => first.Should().Contain(unreachable.ToString()).And.Contain("next start"),
            second => second.Should().Contain(retried.ToString()));
        logger.Messages.Should().ContainSingle(m => m.Contains("checked 2 tenants") && m.Contains("failed on 2 tenants"));
    }
}
