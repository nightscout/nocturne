using System.Data.Common;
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
    public async Task A_renewal_the_ledger_grants_keeps_the_hold_past_the_first_lease_end()
    {
        const int beats = 7;
        var renewal = new Renewal(new Queue<Func<Task<bool>>>(Enumerable.Repeat<Func<Task<bool>>>(() => Task.FromResult(true), beats)));

        for (var beat = 0; beat < beats; beat++)
            await renewal.BeatAsync();

        renewal.Lost.IsCancellationRequested.Should().BeFalse();
        renewal.Troubles.Should().BeEmpty();
        renewal.Extensions.Should().Equal(
            Enumerable.Range(1, beats).Select(beat => renewal.Start + beat * JobRowHold.Renewal + JobRowHold.LeaseLength));
        await renewal.StopAsync();
    }

    [Fact]
    public async Task A_renewal_the_ledger_refuses_loses_the_hold_and_renews_no_more()
    {
        var renewal = new Renewal(new Queue<Func<Task<bool>>>([() => Task.FromResult(false)]));

        await renewal.BeatAsync();
        await renewal.LostAsync();

        renewal.Troubles.Should().Equal((HoldTrouble.Refused, (Exception?)null));
        await renewal.StopAsync();
        renewal.Extensions.Should().HaveCount(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_renewal_the_database_cannot_answer_is_tried_again_and_a_later_one_keeps_the_hold(bool timesOut)
    {
        Exception error = timesOut ? new TimeoutException("The ledger did not answer.") : new LedgerDown();
        var renewal = new Renewal(new Queue<Func<Task<bool>>>([() => Task.FromException<bool>(error), () => Task.FromResult(true)]));

        await renewal.BeatAsync();
        await renewal.BeatAsync();

        renewal.Lost.IsCancellationRequested.Should().BeFalse();
        renewal.Troubles.Should().Equal((HoldTrouble.Retrying, error));
        renewal.Extensions.Should().HaveCount(2);
        await renewal.StopAsync();
    }

    [Fact]
    public async Task A_lease_whose_end_passes_with_no_renewal_is_lost_without_another_try()
    {
        var down = new LedgerDown();
        var renewal = new Renewal(new Queue<Func<Task<bool>>>(
            Enumerable.Repeat<Func<Task<bool>>>(() => Task.FromException<bool>(down), 5)));

        for (var beat = 1; beat * JobRowHold.Renewal < JobRowHold.LeaseLength; beat++)
            await renewal.BeatAsync();
        renewal.Lost.IsCancellationRequested.Should().BeFalse();

        renewal.Time.Advance(JobRowHold.Renewal);
        await renewal.LostAsync();

        renewal.Troubles.Should().HaveCount(5);
        renewal.Troubles.SkipLast(1).Should().AllSatisfy(trouble => trouble.Should().Be((HoldTrouble.Retrying, (Exception?)down)));
        renewal.Troubles[^1].Should().Be((HoldTrouble.RanOut, (Exception?)null));
        renewal.Extensions.Should().HaveCount(4);
        await renewal.StopAsync();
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

    private static JobLease Lease(TimeProvider time) => new(Guid.CreateVersion7(), Job, null, null, 0, time.GetUtcNow(), "me:1");

    /// <summary>
    /// A renewal loop over a ledger that answers each extension with the next of <paramref name="answers"/>,
    /// moved one <see cref="JobRowHold.Renewal"/> at a time.
    /// </summary>
    private sealed class Renewal
    {
        private readonly SemaphoreSlim _extended = new(0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _renewing;

        public Renewal(Queue<Func<Task<bool>>> answers)
        {
            var lease = Lease(Time);
            var ledger = new Mock<IJobLedger>();
            ledger.Setup(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .Returns<JobLease, DateTimeOffset, CancellationToken>((_, until, _) =>
                {
                    Extensions.Add(until);
                    var answer = answers.Dequeue();
                    _extended.Release();
                    return answer();
                });
            Start = Time.GetUtcNow();
            _renewing = JobRowHold.RenewAsync(
                ledger.Object, lease, Start + JobRowHold.LeaseLength, Time, (trouble, error) => Troubles.Add((trouble, error)),
                LostSource, _stop.Token);
        }

        public FakeTimeProvider Time { get; } = new();

        public DateTimeOffset Start { get; }

        public CancellationTokenSource LostSource { get; } = new();

        public CancellationToken Lost => LostSource.Token;

        public List<DateTimeOffset> Extensions { get; } = [];

        public List<(HoldTrouble Trouble, Exception? Error)> Troubles { get; } = [];

        /// <summary>Moves the clock one beat and waits for the extension it asks for.</summary>
        public async Task BeatAsync()
        {
            Time.Advance(JobRowHold.Renewal);
            (await _extended.WaitAsync(Patience)).Should().BeTrue("each beat asks the ledger once");
            await Task.Yield();
        }

        public async Task LostAsync()
        {
            var lost = new TaskCompletionSource();
            await using var _ = Lost.Register(lost.SetResult);
            await lost.Task.WaitAsync(Patience);
        }

        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            await _renewing.WaitAsync(Patience);
        }
    }

    private sealed class LedgerDown() : DbException("The database refused.");
}
