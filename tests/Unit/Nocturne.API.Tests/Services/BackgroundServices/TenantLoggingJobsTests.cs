using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.BackgroundServices;

/// <summary>
/// The per-tenant maintenance jobs name the tenant in what they log, and a run that carries no tenant still finishes.
/// </summary>
[Trait("Category", "Unit")]
public class TenantLoggingJobsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TenantContext Tenant = new(Guid.CreateVersion7(), "clinic-a", "Clinic A", true, IsDemo: false);

    private static JobRun RunFor(TenantContext? tenant, params (Type Service, object Instance)[] services)
    {
        var collection = new ServiceCollection();
        foreach (var (service, instance) in services)
            collection.AddSingleton(service, instance);
        return new JobRun(tenant, null, 0, collection.BuildServiceProvider(), Now);
    }

    private static Mock<IDuplicateReconciler> Reconciler()
    {
        var reconciler = new Mock<IDuplicateReconciler>();
        reconciler
            .Setup(r => r.ReconcileNewLinksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReconcileResult(3, true));
        reconciler.Setup(r => r.RepairStateSpanPrimariesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(0);
        reconciler.Setup(r => r.PruneSingletonLinksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);
        return reconciler;
    }

    [Fact]
    public async Task The_reconciliation_job_logs_the_tenant_slug()
    {
        var logger = new ListLogger<DeduplicationReconciliationJob>();

        await new DeduplicationReconciliationJob(logger).RunAsync(
            RunFor(Tenant, (typeof(IDuplicateReconciler), Reconciler().Object)), CancellationToken.None);

        logger.Messages.Should().ContainSingle().Which.Should().Contain("clinic-a").And.Contain("3 groups merged");
    }

    [Fact]
    public async Task The_reconciliation_job_finishes_a_run_with_no_tenant()
    {
        var outcome = await new DeduplicationReconciliationJob(new ListLogger<DeduplicationReconciliationJob>()).RunAsync(
            RunFor(null, (typeof(IDuplicateReconciler), Reconciler().Object)), CancellationToken.None);

        outcome.Should().Be(JobOutcome.Resume(null, Now + DeduplicationReconciliationJob.Interval));
    }

    [Fact]
    public async Task The_flag_audit_job_warns_per_drifted_record_type_with_the_tenant_slug()
    {
        var reconciler = new Mock<IDuplicateReconciler>();
        reconciler.Setup(r => r.AuditDuplicateFlagsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DuplicateFlagDrift(RecordType.SensorGlucose, 2, 1, 3)]);
        var logger = new ListLogger<DuplicateFlagAuditJob>();

        await new DuplicateFlagAuditJob(logger).RunAsync(
            RunFor(Tenant, (typeof(IDuplicateReconciler), reconciler.Object)), CancellationToken.None);

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("clinic-a").And.Contain("SensorGlucose");
    }

    [Fact]
    public async Task The_flag_audit_job_notes_agreement_with_the_tenant_slug_when_nothing_drifted()
    {
        var reconciler = new Mock<IDuplicateReconciler>();
        reconciler.Setup(r => r.AuditDuplicateFlagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var logger = new ListLogger<DuplicateFlagAuditJob>();

        await new DuplicateFlagAuditJob(logger).RunAsync(
            RunFor(Tenant, (typeof(IDuplicateReconciler), reconciler.Object)), CancellationToken.None);

        logger.Warnings.Should().BeEmpty();
        logger.Messages.Should().ContainSingle().Which.Should().Contain("clinic-a").And.Contain("agree");
    }

    [Fact]
    public async Task The_flag_audit_job_finishes_a_run_with_no_tenant()
    {
        var reconciler = new Mock<IDuplicateReconciler>();
        reconciler.Setup(r => r.AuditDuplicateFlagsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DuplicateFlagDrift(RecordType.SensorGlucose, 1, 0, 1)]);

        var outcome = await new DuplicateFlagAuditJob(new ListLogger<DuplicateFlagAuditJob>()).RunAsync(
            RunFor(null, (typeof(IDuplicateReconciler), reconciler.Object)), CancellationToken.None);

        outcome.Should().Be(JobOutcome.Resume(null, Now + DuplicateFlagAuditJob.Interval));
    }

    [Fact]
    public async Task The_stream_recompute_job_logs_the_tenant_slug_when_readings_changed()
    {
        var glucose = new Mock<ISensorGlucoseRepository>();
        glucose.Setup(g => g.RecomputeStreamsAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(4);
        var logger = new ListLogger<GlucoseStreamRecomputeJob>();

        await new GlucoseStreamRecomputeJob(logger).RunAsync(
            RunFor(Tenant, (typeof(ISensorGlucoseRepository), glucose.Object)), CancellationToken.None);

        logger.Messages.Should().ContainSingle().Which.Should().Contain("clinic-a").And.Contain("4 readings changed");
    }

    [Fact]
    public async Task The_stream_recompute_job_logs_nothing_when_no_reading_changed_and_finishes_with_no_tenant()
    {
        var glucose = new Mock<ISensorGlucoseRepository>();
        glucose.Setup(g => g.RecomputeStreamsAsync(true, It.IsAny<CancellationToken>())).ReturnsAsync(0);
        var logger = new ListLogger<GlucoseStreamRecomputeJob>();

        var outcome = await new GlucoseStreamRecomputeJob(logger).RunAsync(
            RunFor(null, (typeof(ISensorGlucoseRepository), glucose.Object)), CancellationToken.None);

        logger.Messages.Should().BeEmpty();
        outcome.Should().Be(JobOutcome.Resume(null, Now + GlucoseStreamRecomputeJob.Interval));
    }
}
