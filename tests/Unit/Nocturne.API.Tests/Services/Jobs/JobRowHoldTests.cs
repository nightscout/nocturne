using System.Data.Common;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Tests.Services.Jobs;

public class JobRowHoldTests
{
    private const string Job = "connector:tandem";

    [Fact]
    public async Task A_row_another_holder_has_is_busy_and_a_tenant_without_the_row_is_not()
    {
        var tenant = Guid.CreateVersion7();
        var ledger = new Mock<IJobLedger>();
        var time = new FakeTimeProvider();

        var (absent, absentBusy) = await JobRowHold.TryAsync(ledger.Object, "me", Job, tenant, time, _ => { }, CancellationToken.None);
        ledger.Setup(l => l.FindAsync(Job, tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobLedgerEntry(Guid.CreateVersion7(), Job, tenant, null, null, null, "scheduler:1", null, 0, null));
        var (held, heldBusy) = await JobRowHold.TryAsync(ledger.Object, "me", Job, tenant, time, _ => { }, CancellationToken.None);

        (absent, absentBusy).Should().Be(((JobRowHold?)null, false));
        (held, heldBusy).Should().Be(((JobRowHold?)null, true));
        ledger.Verify(l => l.TryHoldAsync("me", Job, tenant, time.GetUtcNow() + JobRowHold.LeaseLength, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Disposing_a_hold_releases_its_lease()
    {
        var time = new FakeTimeProvider();
        var lease = new JobLease(Guid.CreateVersion7(), Job, null, null, 0, time.GetUtcNow(), "me:1");
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("me", Job, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);

        var (hold, busy) = await JobRowHold.TryAsync(ledger.Object, "me", Job, Guid.CreateVersion7(), time, _ => { }, CancellationToken.None);
        busy.Should().BeFalse();
        ledger.Verify(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>()), Times.Never);
        await hold!.DisposeAsync();

        ledger.Verify(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_renewal_the_ledger_refuses_loses_the_hold_and_renews_no_more()
    {
        var (lost, reasons, extensions) = await RenewTwiceAsync(ledger => ledger.ReturnsAsync(false));

        lost.Should().BeTrue();
        extensions.Should().Be(1);
        reasons.Should().Equal([null]);
    }

    [Fact]
    public async Task A_renewal_that_times_out_loses_the_hold_and_renews_no_more()
    {
        var (lost, reasons, extensions) = await RenewTwiceAsync(
            ledger => ledger.ThrowsAsync(new TimeoutException("The ledger did not answer.")));

        lost.Should().BeTrue();
        extensions.Should().Be(1);
        reasons.Should().Equal(["The ledger did not answer."]);
    }

    [Fact]
    public async Task A_renewal_the_database_refuses_loses_the_hold_and_renews_no_more()
    {
        var (lost, reasons, extensions) = await RenewTwiceAsync(ledger => ledger.ThrowsAsync(new LedgerDown()));

        lost.Should().BeTrue();
        extensions.Should().Be(1);
        reasons.Should().Equal(["The database refused."]);
    }

    [Fact]
    public async Task A_renewal_the_ledger_grants_keeps_the_hold()
    {
        var (lost, reasons, extensions) = await RenewTwiceAsync(ledger => ledger.ReturnsAsync(true));

        lost.Should().BeFalse();
        extensions.Should().Be(2);
        reasons.Should().BeEmpty();
    }

    private static async Task<(bool Lost, List<string?> Reasons, int Extensions)> RenewTwiceAsync(
        Action<Moq.Language.Flow.ISetup<IJobLedger, Task<bool>>> answer)
    {
        var time = new FakeTimeProvider();
        var reasons = new List<string?>();
        using var lost = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        using var extended = new SemaphoreSlim(0);
        var lease = new JobLease(Guid.CreateVersion7(), Job, null, null, 0, time.GetUtcNow(), "me:1");
        var ledger = new Mock<IJobLedger>();
        var setup = ledger.Setup(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()));
        setup.Callback(() => extended.Release());
        answer(setup);

        var renewing = JobRowHold.RenewAsync(ledger.Object, lease, time, reasons.Add, lost, stop.Token);
        var extensions = 0;
        foreach (var wait in new[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1) })
        {
            time.Advance(JobRowHold.Renewal);
            if (await extended.WaitAsync(wait))
                extensions++;
        }

        await stop.CancelAsync();
        await renewing.WaitAsync(TimeSpan.FromSeconds(30));

        ledger.Verify(l => l.ExtendLeaseAsync(lease, time.Start + JobRowHold.Renewal + JobRowHold.LeaseLength, It.IsAny<CancellationToken>()), Times.Once);
        return (lost.IsCancellationRequested, reasons, extensions);
    }

    private sealed class LedgerDown() : DbException("The database refused.");
}
