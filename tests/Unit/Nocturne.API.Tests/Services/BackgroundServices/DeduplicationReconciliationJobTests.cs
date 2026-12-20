using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.BackgroundServices;

[Trait("Category", "Unit")]
public class DeduplicationReconciliationJobTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<IDuplicateReconciler> _dedup = new();
    private readonly List<string> _calls = [];
    private readonly ListLogger<DeduplicationReconciliationJob> _logger = new();

    public DeduplicationReconciliationJobTests()
    {
        _dedup
            .Setup(d => d.ReconcileNewLinksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("reconcile"))
            .ReturnsAsync(new ReconcileResult(0, true));
        _dedup
            .Setup(d => d.RepairStateSpanPrimariesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("repair"))
            .ReturnsAsync(0);
        _dedup
            .Setup(d => d.PruneSingletonLinksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("prune"))
            .ReturnsAsync(0);
    }

    [Fact]
    public async Task A_run_reconciles_then_repairs_then_prunes_and_comes_due_an_interval_later()
    {
        var outcome = await RunAsync(active: true);

        _calls.Should().Equal(["reconcile", "repair", "prune"], "a prune may only delete what reconcile has already passed");
        outcome.Should().Be(JobOutcome.Resume(null, Now + DeduplicationReconciliationJob.Interval));
    }

    [Fact]
    public async Task A_run_logs_the_tenant_slug_with_what_it_merged()
    {
        await RunAsync(active: true);

        _logger.Messages.Should().ContainSingle().Which.Should().Contain("tenant t: 0 groups merged");
    }

    [Fact]
    public async Task A_run_with_no_tenant_finishes_and_comes_due_an_interval_later()
    {
        var outcome = await RunAsync(active: true, tenant: false);

        outcome.Should().Be(JobOutcome.Resume(null, Now + DeduplicationReconciliationJob.Interval));
    }

    [Fact]
    public async Task A_failed_reconcile_fails_the_run_before_the_repair_and_the_prune()
    {
        _dedup
            .Setup(d => d.ReconcileNewLinksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        var run = () => RunAsync(active: true);

        await run.Should().ThrowAsync<InvalidOperationException>();
        _calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(7)]
    public async Task A_run_skips_a_batch_on_its_third_failure_whatever_the_run_attempts(int attempts)
    {
        await RunAsync(active: true, attempts);

        _dedup.Verify(d => d.ReconcileNewLinksAsync(
            It.IsAny<int>(), It.IsAny<int>(), 3, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>An inactive tenant's row is left to the scheduler, which does not claim it.</summary>
    [Fact]
    public void An_inactive_tenants_row_is_not_claimed() =>
        new DeduplicationReconciliationJob(NullLogger<DeduplicationReconciliationJob>.Instance).SkipsInactiveTenants.Should().BeTrue();

    private async Task<JobOutcome> RunAsync(bool active, int attempts = 0, bool tenant = true)
    {
        await using var services = new ServiceCollection().AddSingleton(_dedup.Object).BuildServiceProvider();
        var context = tenant ? new TenantContext(Guid.CreateVersion7(), "t", "T", active, IsDemo: false) : null;
        return await new DeduplicationReconciliationJob(_logger)
            .RunAsync(new JobRun(context, null, attempts, services, Now), CancellationToken.None);
    }
}
