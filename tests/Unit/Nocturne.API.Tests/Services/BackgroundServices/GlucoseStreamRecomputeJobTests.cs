using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.BackgroundServices;

[Trait("Category", "Unit")]
public class GlucoseStreamRecomputeJobTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<ISensorGlucoseRepository> _glucose = new();
    private readonly Mock<ITenantCache> _cache = new();

    [Fact]
    public void Each_tenant_runs_once_a_day_spread_over_the_day()
    {
        var job = new GlucoseStreamRecomputeJob(NullLogger<GlucoseStreamRecomputeJob>.Instance);

        job.Name.Should().Be(ISensorGlucoseRepository.RecomputeStreamsJob);
        job.Enrolment.Should().Be(JobEnrolment.PerTenant);
        job.Spread.Should().Be(TimeSpan.FromDays(1));
    }

    [Fact]
    public async Task A_run_walks_the_tenants_history_stamping_what_it_promotes_and_comes_due_a_day_later()
    {
        _glucose.Setup(g => g.RecomputeStreamsAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(3);

        var outcome = await RunAsync(new GlucoseStreamRecomputeJob(NullLogger<GlucoseStreamRecomputeJob>.Instance));

        _glucose.Verify(g => g.RecomputeStreamsAsync(true, It.IsAny<CancellationToken>()), Times.Once);
        _glucose.Verify(g => g.RecomputeStreamsAsync(false, It.IsAny<CancellationToken>()), Times.Never);
        outcome.Should().Be(JobOutcome.Resume(null, Now + TimeSpan.FromDays(1)));
    }

    [Fact]
    public async Task A_run_logs_the_tenant_slug_when_readings_changed()
    {
        _glucose.Setup(g => g.RecomputeStreamsAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(4);
        var logger = new ListLogger<GlucoseStreamRecomputeJob>();

        await RunAsync(new GlucoseStreamRecomputeJob(logger));

        logger.Messages.Should().ContainSingle().Which.Should().Contain("tenant t: 4 readings changed");
    }

    [Fact]
    public async Task A_run_with_no_tenant_finishes_and_logs_nothing_when_no_reading_changed()
    {
        _glucose.Setup(g => g.RecomputeStreamsAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(0);
        var logger = new ListLogger<GlucoseStreamRecomputeJob>();

        var outcome = await RunAsync(new GlucoseStreamRecomputeJob(logger), tenant: false);

        logger.Messages.Should().BeEmpty();
        outcome.Should().Be(JobOutcome.Resume(null, Now + TimeSpan.FromDays(1)));
    }

    [Fact]
    public async Task A_requested_run_stamps_what_it_promotes_and_ends_when_done()
    {
        _glucose.Setup(g => g.RecomputeStreamsAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(3);
        var job = new GlucoseStreamRequestedRecomputeJob();

        var outcome = await RunAsync(job);

        job.Name.Should().Be(ISensorGlucoseRepository.RecomputeStreamsRequestedJob);
        job.Enrolment.Should().Be(JobEnrolment.OnRequest);
        job.SkipsInactiveTenants.Should().BeTrue();
        _glucose.Verify(g => g.RecomputeStreamsAsync(true, It.IsAny<CancellationToken>()), Times.Once);
        _glucose.Verify(g => g.RecomputeStreamsAsync(false, It.IsAny<CancellationToken>()), Times.Never);
        outcome.Should().Be(JobOutcome.Done);
    }

    [Fact]
    public async Task A_repair_s_run_stamps_nothing_and_ends_when_done()
    {
        _glucose.Setup(g => g.RecomputeStreamsAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync(3);
        var job = new GlucoseStreamRepairRecomputeJob();

        var outcome = await RunAsync(job);

        job.Name.Should().Be(ISensorGlucoseRepository.RecomputeStreamsRepairJob);
        job.Enrolment.Should().Be(JobEnrolment.OnRequest);
        job.SkipsInactiveTenants.Should().BeTrue();
        _glucose.Verify(g => g.RecomputeStreamsAsync(false, It.IsAny<CancellationToken>()), Times.Once);
        _glucose.Verify(g => g.RecomputeStreamsAsync(true, It.IsAny<CancellationToken>()), Times.Never);
        outcome.Should().Be(JobOutcome.Done);
    }

    public static TheoryData<string> Jobs => new()
    {
        ISensorGlucoseRepository.RecomputeStreamsJob,
        ISensorGlucoseRepository.RecomputeStreamsRequestedJob,
        ISensorGlucoseRepository.RecomputeStreamsRepairJob,
    };

    private static IScheduledJob JobNamed(string name) =>
        new IScheduledJob[]
        {
            new GlucoseStreamRecomputeJob(NullLogger<GlucoseStreamRecomputeJob>.Instance),
            new GlucoseStreamRequestedRecomputeJob(),
            new GlucoseStreamRepairRecomputeJob(),
        }.Single(job => job.Name == name);

    [Theory]
    [MemberData(nameof(Jobs))]
    public async Task A_run_that_changed_a_reading_clears_every_ehba1c_timeline(string job)
    {
        _glucose.Setup(g => g.RecomputeStreamsAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);

        await RunAsync(JobNamed(job));

        _cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.EHbA1c, It.IsAny<CancellationToken>()), Times.Once);
        _cache.VerifyNoOtherCalls();
    }

    [Theory]
    [MemberData(nameof(Jobs))]
    public async Task A_run_that_changed_no_reading_clears_nothing(string job)
    {
        _glucose.Setup(g => g.RecomputeStreamsAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);

        await RunAsync(JobNamed(job));

        _cache.Invocations.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Jobs))]
    public async Task A_run_that_stopped_part_way_clears_every_ehba1c_timeline(string job)
    {
        _glucose.Setup(g => g.RecomputeStreamsAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());

        var run = () => RunAsync(JobNamed(job));

        await run.Should().ThrowAsync<TimeoutException>();
        _cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.EHbA1c, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>An inactive tenant's row is left to the scheduler, which does not claim it.</summary>
    [Fact]
    public void An_inactive_tenants_row_is_not_claimed() =>
        new GlucoseStreamRecomputeJob(NullLogger<GlucoseStreamRecomputeJob>.Instance).SkipsInactiveTenants.Should().BeTrue();

    private async Task<JobOutcome> RunAsync(IScheduledJob job, bool tenant = true)
    {
        await using var services = new ServiceCollection().AddSingleton(_glucose.Object).AddSingleton(_cache.Object).BuildServiceProvider();
        var context = tenant ? new TenantContext(Guid.CreateVersion7(), "t", "T", true, IsDemo: false) : null;
        return await job
            .RunAsync(new JobRun(context, null, 0, services, Now), CancellationToken.None);
    }
}
