using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Tests.Services.Jobs;

public class JobRowHoldTests
{
    private const string Job = "connector:tandem";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_row_another_holder_has_is_busy_and_a_tenant_without_the_row_is_not()
    {
        var tenant = Guid.CreateVersion7();
        var ledger = new Mock<IJobLedger>();
        var time = new FakeTimeProvider();

        var (absent, absentBusy) = await JobRowHold.TryAsync(ledger.Object, "me", Job, tenant, time, (_, _) => { }, CancellationToken.None);
        ledger.Setup(l => l.FindAsync(Job, tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobLedgerEntry(Guid.CreateVersion7(), Job, tenant, null, null, null, "scheduler:1", null, 0, null));
        var (held, heldBusy) = await JobRowHold.TryAsync(ledger.Object, "me", Job, tenant, time, (_, _) => { }, CancellationToken.None);

        (absent, absentBusy).Should().Be(((JobRowHold?)null, false));
        (held, heldBusy).Should().Be(((JobRowHold?)null, true));
        ledger.Verify(l => l.TryHoldAsync("me", Job, tenant, time.GetUtcNow() + JobRowHold.LeaseLength, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Disposing_a_hold_releases_its_lease()
    {
        var time = new FakeTimeProvider();
        var lease = Lease(time);
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("me", Job, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);

        var (hold, busy) = await JobRowHold.TryAsync(ledger.Object, "me", Job, Guid.CreateVersion7(), time, (_, _) => { }, CancellationToken.None);
        busy.Should().BeFalse();
        ledger.Verify(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>()), Times.Never);
        await hold!.DisposeAsync();

        ledger.Verify(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_renewal_that_fails_any_other_way_loses_the_hold_and_disposing_it_still_releases_the_row()
    {
        var time = new FakeTimeProvider();
        var lease = Lease(time);
        var broken = new InvalidOperationException("The pool is exhausted.");
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("me", Job, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);
        ledger.Setup(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ThrowsAsync(broken);
        var troubles = new List<(HoldTrouble, Exception?)>();

        var (hold, _) = await JobRowHold.TryAsync(
            ledger.Object, "me", Job, Guid.CreateVersion7(), time, (trouble, error) => troubles.Add((trouble, error)), CancellationToken.None);
        var lost = new TaskCompletionSource();
        hold!.Lost.Register(lost.SetResult);
        time.Advance(JobRowHold.Renewal);
        await lost.Task.WaitAsync(Patience);
        await hold.DisposeAsync();

        troubles.Should().Equal((HoldTrouble.Broken, broken));
        ledger.Verify(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_renewal_that_fails_as_the_hold_is_disposed_neither_surfaces_nor_keeps_the_row()
    {
        var time = new FakeTimeProvider();
        var lease = Lease(time);
        var extending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("me", Job, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);
        ledger.Setup(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns<JobLease, DateTimeOffset, CancellationToken>(async (_, _, ct) =>
            {
                extending.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { }, TaskScheduler.Default);
                throw new LedgerDown();
            });
        var troubles = new List<(HoldTrouble, Exception?)>();

        var (hold, _) = await JobRowHold.TryAsync(
            ledger.Object, "me", Job, Guid.CreateVersion7(), time, (trouble, error) => troubles.Add((trouble, error)), CancellationToken.None);
        time.Advance(JobRowHold.Renewal);
        await extending.Task.WaitAsync(Patience);

        await hold!.Invoking(h => h.DisposeAsync().AsTask()).Should().NotThrowAsync();

        troubles.Should().BeEmpty();
        ledger.Verify(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_hold_extends_its_lease_to_the_hold_lease_length_past_each_beat()
    {
        var time = new FakeTimeProvider();
        var lease = Lease(time);
        var start = time.GetUtcNow();
        var extended = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("me", Job, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);
        ledger.Setup(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback<JobLease, DateTimeOffset, CancellationToken>((_, until, _) => extended.TrySetResult(until))
            .ReturnsAsync(true);

        var (hold, _) = await JobRowHold.TryAsync(ledger.Object, "me", Job, Guid.CreateVersion7(), time, (_, _) => { }, CancellationToken.None);
        time.Advance(JobRowHold.Renewal);
        var until = await extended.Task.WaitAsync(Patience);
        await hold!.DisposeAsync();

        until.Should().Be(start + TimeSpan.FromMinutes(1) + TimeSpan.FromMinutes(5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_release_the_database_cannot_answer_does_not_escape_the_dispose_and_reaches_the_callback(bool timesOut)
    {
        var time = new FakeTimeProvider();
        var lease = Lease(time);
        Exception error = timesOut ? new TimeoutException("The ledger did not answer.") : new LedgerDown();
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("me", Job, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);
        ledger.Setup(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>())).ThrowsAsync(error);
        var troubles = new List<(HoldTrouble, Exception?)>();

        var (hold, _) = await JobRowHold.TryAsync(
            ledger.Object, "me", Job, Guid.CreateVersion7(), time, (trouble, e) => troubles.Add((trouble, e)), CancellationToken.None);

        await hold!.Invoking(h => h.DisposeAsync().AsTask()).Should().NotThrowAsync();
        troubles.Should().Equal((HoldTrouble.ReleaseFailed, error));
    }

    [Fact]
    public async Task A_release_that_fails_any_other_way_still_escapes_the_dispose()
    {
        var time = new FakeTimeProvider();
        var lease = Lease(time);
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("me", Job, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);
        ledger.Setup(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("The pool is exhausted."));

        var (hold, _) = await JobRowHold.TryAsync(
            ledger.Object, "me", Job, Guid.CreateVersion7(), time, (_, _) => { }, CancellationToken.None);

        await hold!.Invoking(h => h.DisposeAsync().AsTask()).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_release_waits_for_the_renewal_in_flight_to_end()
    {
        var time = new FakeTimeProvider();
        var lease = Lease(time);
        var extending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.TryHoldAsync("me", Job, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease);
        ledger.Setup(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns<JobLease, DateTimeOffset, CancellationToken>(async (_, _, ct) =>
            {
                extending.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { }, TaskScheduler.Default);
                await Task.Delay(100);
                order.Add("renewal ended");
                return true;
            });
        ledger.Setup(l => l.ReleaseAsync(lease, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("released"))
            .Returns(Task.CompletedTask);

        var (hold, _) = await JobRowHold.TryAsync(
            ledger.Object, "me", Job, Guid.CreateVersion7(), time, (_, _) => { }, CancellationToken.None);
        time.Advance(JobRowHold.Renewal);
        await extending.Task.WaitAsync(Patience);
        await hold!.DisposeAsync();

        order.Should().Equal("renewal ended", "released");
    }

    private static JobLease Lease(TimeProvider time) => new(Guid.CreateVersion7(), Job, null, null, 0, time.GetUtcNow(), "me:1");
}
