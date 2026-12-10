using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Tests.Shared.Infrastructure;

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
    private static readonly TimeSpan Jitter = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task A_renewal_the_ledger_grants_keeps_the_lease_past_the_first_lease_end()
    {
        const int beats = 8;
        var renewal = new Renewal(new Queue<Func<Task<bool>>>(Enumerable.Repeat<Func<Task<bool>>>(() => Task.FromResult(true), beats)));

        for (var beat = 0; beat < beats; beat++)
            await renewal.BeatAsync();

        renewal.Lost.IsCancellationRequested.Should().BeFalse("each granted renewal moved the lease end past the first lease's");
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
        await renewal.AssertRenewsNoMoreAsync();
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

    [Theory]
    [InlineData(40, 120, false)]
    [InlineData(40, 120, true)]
    [InlineData(60, 300, false)]
    [InlineData(60, 300, true)]
    public async Task A_failed_renewal_whose_next_beat_would_fall_after_the_lease_end_loses_the_lease_at_once(
        int beatSeconds, int leaseSeconds, bool timesOut)
    {
        var beat = TimeSpan.FromSeconds(beatSeconds);
        var length = TimeSpan.FromSeconds(leaseSeconds);
        var beatsInLease = (int)(length / beat);
        var answers = new Queue<Func<Task<bool>>>(
            [() => Task.FromResult(true), .. Enumerable.Repeat<Func<Task<bool>>>(
                () => Task.FromException<bool>(timesOut ? new TimeoutException("The ledger did not answer.") : new LedgerDown()), beatsInLease)]);
        var renewal = new Renewal(answers, beat, length);

        await renewal.BeatAsync(beat + Jitter);
        await renewal.BeatAsync(beat - Jitter);
        renewal.Lost.IsCancellationRequested.Should().BeFalse("the next beat still falls inside the lease");
        for (var at = 3; at <= beatsInLease; at++)
        {
            await renewal.BeatAsync(beat);
            renewal.Lost.IsCancellationRequested.Should().BeFalse("the next beat still falls inside the lease");
        }

        await renewal.BeatAsync(beat);
        await renewal.LostAsync();

        renewal.Troubles[^1].Trouble.Should().Be(HoldTrouble.RanOut);
        renewal.Troubles[^1].Error.Should().BeOfType(timesOut ? typeof(TimeoutException) : typeof(LedgerDown));
        renewal.Troubles.Take(beatsInLease - 1).Should().OnlyContain(t => t.Trouble == HoldTrouble.Retrying);
        renewal.Troubles.Should().HaveCount(beatsInLease);
        renewal.Extensions.Should().HaveCount(beatsInLease + 1);
        await renewal.AssertRenewsNoMoreAsync();
        await renewal.StopAsync();
    }

    [Fact]
    public async Task A_failed_renewal_that_took_a_whole_beat_is_tried_again_at_once()
    {
        var inFlight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = () => Task.FromException<bool>(new LedgerDown());
        var renewal = new Renewal(new Queue<Func<Task<bool>>>([fail, fail, fail, () => inFlight.Task, () => Task.FromResult(true)]));

        for (var at = 1; at <= 3; at++)
            await renewal.BeatAsync();
        await renewal.BeatAsync(Beat + Jitter);
        renewal.Time.Advance(Beat);
        inFlight.SetException(new LedgerDown());
        await renewal.ExtendedAsync();

        renewal.Lost.IsCancellationRequested.Should().BeFalse("the missed beat was due before the lease's end");
        renewal.Extensions.Should().HaveCount(5);
        renewal.Troubles.Should().HaveCount(4).And.OnlyContain(t => t.Trouble == HoldTrouble.Retrying);
        await renewal.StopAsync();
    }

    [Fact]
    public async Task A_failed_renewal_that_overran_the_lease_end_loses_the_lease_once()
    {
        var inFlight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = () => Task.FromException<bool>(new LedgerDown());
        var renewal = new Renewal(new Queue<Func<Task<bool>>>([fail, fail, fail, () => inFlight.Task]));

        for (var at = 1; at <= 4; at++)
            await renewal.BeatAsync();
        renewal.Time.Advance(LeaseLength);
        await renewal.LostAsync();
        inFlight.SetException(new LedgerDown());
        await renewal.AssertRenewsNoMoreAsync();

        renewal.Troubles.Should().HaveCount(4);
        renewal.Troubles.Take(3).Should().OnlyContain(t => t.Trouble == HoldTrouble.Retrying);
        renewal.Troubles[^1].Should().Be((HoldTrouble.RanOut, (Exception?)null));
        await renewal.StopAsync();
    }

    [Fact]
    public async Task A_failed_renewal_handled_as_the_lease_end_passes_tells_only_that_the_lease_ran_out()
    {
        var time = new AdvancingAfterARead();
        var lease = Lease(time);
        var beatDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ledger = new Mock<IJobLedger>();
        ledger.Setup(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns<JobLease, DateTimeOffset, CancellationToken>(async (_, _, _) =>
            {
                await beatDone.Task;
                time.AfterNextRead = () => time.Advance(LeaseLength);
                throw new LedgerDown();
            });
        var troubles = new List<HoldTrouble>();
        var lost = new TaskCompletionSource();
        using var lostSource = new CancellationTokenSource();
        await using var _ = lostSource.Token.Register(lost.SetResult);
        using var stop = new CancellationTokenSource();
        var renewing = JobLeaseRenewal.RunAsync(
            ledger.Object, lease, time.GetUtcNow() + LeaseLength, Beat, LeaseLength, time,
            (trouble, _) => troubles.Add(trouble), lostSource, stop.Token);

        time.Advance(Beat);
        beatDone.SetResult();
        await lost.Task.WaitAsync(Patience);
        time.Advance(Beat);
        await renewing.WaitAsync(Patience);

        troubles.Should().Equal(HoldTrouble.RanOut);
        ledger.Verify(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_renewal_still_running_at_the_lease_end_loses_the_lease_before_the_call_returns()
    {
        var release = new TaskCompletionSource<bool>();
        var renewal = new Renewal(new Queue<Func<Task<bool>>>([() => release.Task]));

        await renewal.BeatAsync();
        renewal.Lost.IsCancellationRequested.Should().BeFalse();
        renewal.Time.Advance(LeaseLength - Beat);
        await renewal.LostAsync();

        release.Task.IsCompleted.Should().BeFalse();
        renewal.Troubles.Should().Equal((HoldTrouble.RanOut, (Exception?)null));
        release.SetResult(true);
        await renewal.AssertRenewsNoMoreAsync();
        await renewal.StopAsync();
        renewal.Extensions.Should().HaveCount(1, "a lease already lost is not renewed, though the call that ran over its end was granted");
        renewal.Troubles.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_granted_renewal_moves_the_lease_end_and_a_call_still_running_at_the_new_end_loses_the_lease()
    {
        var release = new TaskCompletionSource<bool>();
        var renewal = new Renewal(new Queue<Func<Task<bool>>>([() => Task.FromResult(true), () => release.Task]));

        await renewal.BeatAsync();
        await renewal.BeatAsync();
        renewal.Time.Advance(LeaseLength - 2 * Beat);
        renewal.Lost.IsCancellationRequested.Should().BeFalse("the granted renewal moved the lease end a beat later");

        renewal.Time.Advance(Beat);
        await renewal.LostAsync();

        release.Task.IsCompleted.Should().BeFalse();
        renewal.Troubles.Should().Equal((HoldTrouble.RanOut, (Exception?)null));
        release.SetResult(true);
        await renewal.StopAsync();
    }

    [Fact]
    public async Task A_lease_already_past_its_end_when_the_loop_starts_is_lost_at_once()
    {
        var time = new FakeTimeProvider();
        var lease = Lease(time);
        var troubles = new List<HoldTrouble>();
        using var lost = new CancellationTokenSource();
        var isLost = new TaskCompletionSource();
        await using var _ = lost.Token.Register(isLost.SetResult);
        using var stop = new CancellationTokenSource();
        var renewing = JobLeaseRenewal.RunAsync(
            new Mock<IJobLedger>().Object, lease, time.GetUtcNow() - Beat, Beat, LeaseLength, time,
            (trouble, _) => troubles.Add(trouble), lost, stop.Token);

        await isLost.Task.WaitAsync(Patience);

        troubles.Should().Equal(HoldTrouble.RanOut);
        await stop.CancelAsync();
        await renewing.WaitAsync(Patience);
    }

    [Fact]
    public async Task The_lease_end_tells_nothing_once_the_loop_has_stopped()
    {
        var renewal = new Renewal(new Queue<Func<Task<bool>>>([() => Task.FromResult(true)]));

        await renewal.BeatAsync();
        await renewal.StopAsync();
        renewal.Time.Advance(LeaseLength * 2);

        renewal.Lost.IsCancellationRequested.Should().BeFalse();
        renewal.Troubles.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_callback_on_the_lost_token_that_throws_neither_escapes_nor_changes_what_the_loss_was(bool refused)
    {
        var broken = new InvalidOperationException("The pool is exhausted.");
        var renewal = new Renewal(new Queue<Func<Task<bool>>>(
            [refused ? () => Task.FromResult(false) : () => Task.FromException<bool>(broken)]));
        var callback = new InvalidOperationException("A callback threw.");
        renewal.Lost.Register(() => throw callback);

        await renewal.BeatAsync();
        await renewal.LostAsync();
        await renewal.StopAsync();

        renewal.Troubles.Select(t => t.Trouble).Should().Equal(
            refused ? HoldTrouble.Refused : HoldTrouble.Broken, HoldTrouble.CancellationFailed);
        renewal.Troubles[1].Error.Should().BeOfType<AggregateException>().Which.InnerExceptions.Should().Equal(callback);
        renewal.Lost.IsCancellationRequested.Should().BeTrue();
    }

    private static JobLease Lease(TimeProvider time) =>
        new(Guid.CreateVersion7(), "probe", null, null, 0, time.GetUtcNow(), "me:1");

    /// <summary>A clock that, once asked, runs an action right after the next time it is read.</summary>
    private sealed class AdvancingAfterARead : FakeTimeProvider
    {
        private Action? _after;

        public Action? AfterNextRead
        {
            set => Volatile.Write(ref _after, value);
        }

        public override DateTimeOffset GetUtcNow()
        {
            var now = base.GetUtcNow();
            var after = Interlocked.Exchange(ref _after, null);
            after?.Invoke();
            return now;
        }
    }

    /// <summary>
    /// A renewal loop over a ledger that answers each extension with the next of its answers,
    /// moved one beat at a time.
    /// </summary>
    private sealed class Renewal
    {
        private readonly SemaphoreSlim _extended = new(0);
        private readonly SemaphoreSlim _told = new(0);
        private bool _lastAnswerFailed;
        private bool _lastAnswerGranted;
        private int _troublesAwaited;
        private int _troublesExpected;
        private int _deadlineMoves;
        private readonly CancellationTokenSource _stop = new();
        private readonly TimeSpan _beat;
        private readonly Task _renewing;

        public Renewal(Queue<Func<Task<bool>>> answers, TimeSpan? beat = null, TimeSpan? leaseLength = null)
        {
            _beat = beat ?? Beat;
            var lease = Lease(Time);
            var ledger = new Mock<IJobLedger>();
            ledger.Setup(l => l.ExtendLeaseAsync(lease, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .Returns<JobLease, DateTimeOffset, CancellationToken>((_, until, _) =>
                {
                    Extensions.Add(until);
                    var answered = answers.Dequeue()();
                    _lastAnswerFailed = answered is { IsCompleted: true } and ({ IsFaulted: true } or { IsCanceled: true } or { Result: false });
                    _lastAnswerGranted = answered is { IsCompletedSuccessfully: true, Result: true };
                    _extended.Release();
                    return answered;
                });
            Start = Time.GetUtcNow();
            _renewing = JobLeaseRenewal.RunAsync(
                ledger.Object, lease, Start + (leaseLength ?? LeaseLength), _beat, leaseLength ?? LeaseLength, Time,
                (trouble, error) =>
                {
                    Troubles.Add((trouble, error));
                    _told.Release();
                }, LostSource, _stop.Token);
        }

        public TimerObservingClock Time { get; } = new();

        public DateTimeOffset Start { get; }

        public CancellationTokenSource LostSource { get; } = new();

        public CancellationToken Lost => LostSource.Token;

        public List<DateTimeOffset> Extensions { get; } = [];

        public List<(HoldTrouble Trouble, Exception? Error)> Troubles { get; } = [];

        public Task BeatAsync() => BeatAsync(_beat);

        public async Task BeatAsync(TimeSpan step)
        {
            Time.Advance(step);
            (await _extended.WaitAsync(Patience)).Should().BeTrue("each beat asks the ledger once");
            if (_lastAnswerGranted)
                await GrantHandledAsync();
            if (_lastAnswerFailed)
                _troublesExpected++;
            for (; _troublesAwaited < _troublesExpected; _troublesAwaited++)
                (await _told.WaitAsync(Patience)).Should().BeTrue("a beat the ledger failed is handled before the clock moves again");
            await Task.Yield();
        }

        /// <summary>Waits for the loop to have moved the lease end for a renewal the ledger granted.</summary>
        public Task GrantHandledAsync() => Time.WaitForChangedAsync(
            ++_deadlineMoves, timer => timer.IsOneShot, "a granted renewal to move the lease end before the clock moves again", Patience);

        /// <summary>Waits for the loop to ask the ledger again without moving the clock.</summary>
        public async Task ExtendedAsync() =>
            (await _extended.WaitAsync(Patience)).Should().BeTrue("the loop asks the ledger again");

        /// <summary>
        /// Moves the clock another beat, waits for the loop to end at it, and checks that it neither asked the ledger nor
        /// told anyone. Call it once the loop has handled the last answer.
        /// </summary>
        public async Task AssertRenewsNoMoreAsync()
        {
            var (troubles, extensions) = (Troubles.Count, Extensions.Count);
            Time.Advance(_beat);
            await _renewing.WaitAsync(Patience);
            Troubles.Should().HaveCount(troubles);
            Extensions.Should().HaveCount(extensions);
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
}
