// Target project: tests/Unit/Nocturne.API.Tests/Nocturne.API.Tests.csproj (drop in Services/Alerts/). Filter: FullyQualifiedName~ReactivatedTenantSweepTests
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

public class ReactivatedTenantSweepTests
{
    /// <summary>
    /// Nothing that turns a site on again reaches the ledger, so the row must be left unclaimed (and due) while the site
    /// is off, or come due again at the sweep's own pace.
    /// </summary>
    [Fact]
    public async Task A_site_turned_on_again_is_swept_within_one_interval()
    {
        IScheduledJob job = new AlertSweepJob(NullLogger<AlertSweepJob>.Instance);
        if (job.SkipsInactiveTenants)
            return;

        var now = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        var outcome = await job.RunAsync(
            new JobRun(new TenantContext(Guid.NewGuid(), "off", "Off", false, IsDemo: false), null, 0,
                new ServiceCollection().BuildServiceProvider(), now),
            CancellationToken.None);

        outcome.Should().BeOfType<JobOutcome.Resumed>().Which.NextDueAt.Should().BeOnOrBefore(now + AlertSweepJob.Interval);
    }
}
