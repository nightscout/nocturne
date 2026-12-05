using System.Data.Common;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Tests.Services.Jobs;

/// <summary>
/// <see cref="JobLeaseRenewal"/>'s rule, over a beat and a lease length that are neither the scheduler's nor the
/// hold's, so a loop that read either pair would fail them.
/// </summary>
[Trait("Category", "Unit")]
public class JobLeaseRenewalTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Beat = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LeaseLength = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task A_renewal_the_ledger_grants_keeps_the_lease_past_the_first_lease_end()
    {
        const int beats = 8;
        var renewal = new Renewal(new Queue<Func<Task<bool>>>(Enumerable.Repeat<Func<Task<bool>>>(() => Task.FromResult(true), beats)));

        for (var beat = 0; beat < beats; beat++)
            await renewal.BeatAsync();

        renewal.Lost.IsCancellationRequested.Should().BeFalse();
        renewal.Troubles.Should().BeEmpty();
        renewal.Extensions.Should().Equal(
            Enumerable.Range(1, beats).Select(beat => renewal.Start + beat * Beat + LeaseLength));
        await renewal.StopAsync();
    }

    [Fact]
    public async Task A_renewal_the_ledger_refuses_loses_the_lease_and_renews_no_more()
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
    public async Task A_renewal_the_database_cannot_answer_is_tried_again_and_a_later_one_keeps_the_lease(bool timesOut)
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
            Enumerable.Repeat<Func<Task<bool>>>(() => Task.FromException<bool>(down), 8)));
        var beatsInLease = (int)(LeaseLength / Beat);

        for (var beat = 1; beat < beatsInLease; beat++)
            await renewal.BeatAsync();
        renewal.Lost.IsCancellationRequested.Should().BeFalse();

        renewal.Time.Advance(Beat);
        await renewal.LostAsync();

        renewal.Troubles.Should().HaveCount(beatsInLease);
        renewal.Troubles.SkipLast(1).Should().AllSatisfy(trouble => trouble.Should().Be((HoldTrouble.Retrying, (Exception?)down)));
        renewal.Troubles[^1].Should().Be((HoldTrouble.RanOut, (Exception?)null));
        renewal.Extensions.Should().HaveCount(beatsInLease - 1);
        await renewal.StopAsync();
    }

    [Fact]
    public async Task A_renewal_that_fails_any_other_way_loses_the_lease_and_renews_no_more()
    {
        var broken = new InvalidOperationException("The pool is exhausted.");
        var renewal = new Renewal(new Queue<Func<Task<bool>>>([() => Task.FromException<bool>(broken), () => Task.FromResult(true)]));

        await renewal.BeatAsync();
        await renewal.LostAsync();

        renewal.Troubles.Should().Equal((HoldTrouble.Broken, (Exception?)broken));
        await renewal.StopAsync();
        renewal.Extensions.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_cancelled_extension_the_loop_did_not_ask_for_loses_the_lease()
    {
        var renewal = new Renewal(new Queue<Func<Task<bool>>>([() => Task.FromException<bool>(new TaskCanceledException())]));

        await renewal.BeatAsync();
        await renewal.LostAsync();

        renewal.Troubles.Should().ContainSingle().Which.Trouble.Should().Be(HoldTrouble.Broken);
        await renewal.StopAsync();
    }

    private static JobLease Lease(TimeProvider time) =>
        new(Guid.CreateVersion7(), "probe", null, null, 0, time.GetUtcNow(), "me:1");

    /// <summary>
    /// A renewal loop over a ledger that answers each extension with the next of its answers,
    /// moved one <see cref="Beat"/> at a time.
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
            _renewing = JobLeaseRenewal.RunAsync(
                ledger.Object, lease, Start + LeaseLength, Beat, LeaseLength, Time,
                (trouble, error) => Troubles.Add((trouble, error)), LostSource, _stop.Token);
        }

        public FakeTimeProvider Time { get; } = new();

        public DateTimeOffset Start { get; }

        public CancellationTokenSource LostSource { get; } = new();

        public CancellationToken Lost => LostSource.Token;

        public List<DateTimeOffset> Extensions { get; } = [];

        public List<(HoldTrouble Trouble, Exception? Error)> Troubles { get; } = [];

        public async Task BeatAsync()
        {
            Time.Advance(Beat);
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
