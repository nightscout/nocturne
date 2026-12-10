using System.Data.Common;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Jobs;

/// <summary>
/// The one loop that keeps a <c>job_ledger</c> lease alive for whoever holds the row: <see cref="JobScheduler"/>
/// for a scheduled run, <see cref="JobRowHold"/> for a manual one.
/// </summary>
/// <remarks>
/// A renewal the database cannot answer (<see cref="DbException"/>, <see cref="TimeoutException"/>) is tried
/// again at the next beat, unless that beat would fall after the lease's end: then the lease is lost at once,
/// since the row is claimable by another run from its end. A failed call that took at least a beat is tried
/// again at once while the lease is still held, since the timer's missed beat is already due. The lost source is cancelled when the ledger
/// answers that the lease is no longer held, when the lease's end passes with no renewal, or when a renewal
/// fails any other way; the holder must then write nothing more, since another run may hold the row by then.
/// The lease's end is also a deadline on the <see cref="TimeProvider"/>, moved on every granted renewal, so a
/// renewal call still in flight at the end cannot keep the holder running past the point another run can claim
/// the row. A loss is told and cancelled once, by whichever of the deadline and the loop gets there first, and the
/// loop renews and retries nothing after it, except a retry the loop is already telling when the deadline fires. The
/// deadline is disposed by awaiting it, so a callback already running finishes before the holder can dispose the lost
/// source.
/// </remarks>
internal static class JobLeaseRenewal
{
    /// <summary>
    /// Renews <paramref name="lease"/>, held until <paramref name="heldUntil"/>, to <paramref name="leaseLength"/>
    /// past each beat, every <paramref name="beat"/> until <paramref name="ct"/>, cancelling
    /// <paramref name="lostSource"/> once it is lost. <paramref name="told"/> hears of every renewal that did
    /// not extend the lease, with the error when there was one, and of a callback on the lost token that threw.
    /// Never throws.
    /// </summary>
    internal static async Task RunAsync(
        IJobLedger ledger, JobLease lease, DateTimeOffset heldUntil, TimeSpan beat, TimeSpan leaseLength, TimeProvider time,
        Action<HoldTrouble, Exception?> told, CancellationTokenSource lostSource, CancellationToken ct)
    {
        var lostOnce = 0;
        using var timer = new PeriodicTimer(beat, time);
        await using var deadline = time.CreateTimer(
            _ =>
            {
                if (!ct.IsCancellationRequested)
                    Lose(HoldTrouble.RanOut, null);
            },
            null, DueIn(heldUntil), Timeout.InfiniteTimeSpan);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (IsLost())
                    return;

                var beatAt = time.GetUtcNow();
                if (beatAt >= heldUntil)
                {
                    Lose(HoldTrouble.RanOut, null);
                    return;
                }

                try
                {
                    var until = time.GetUtcNow() + leaseLength;
                    if (!await ledger.ExtendLeaseAsync(lease, until, ct))
                    {
                        Lose(HoldTrouble.Refused, null);
                        return;
                    }

                    heldUntil = until;
                    deadline.Change(DueIn(until), Timeout.InfiniteTimeSpan);
                }
                catch (DbException ex) when (!ct.IsCancellationRequested)
                {
                    if (Retry(ex, beatAt))
                        return;
                }
                catch (TimeoutException ex) when (!ct.IsCancellationRequested)
                {
                    if (Retry(ex, beatAt))
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            if (!ct.IsCancellationRequested)
                Lose(HoldTrouble.Broken, ex);
        }

        bool Retry(Exception error, DateTimeOffset beatAt)
        {
            var now = time.GetUtcNow();
            if (IsLost())
                return true;

            if (now < heldUntil && (now - beatAt >= beat || now + beat <= heldUntil))
            {
                told(HoldTrouble.Retrying, error);
                return false;
            }

            Lose(HoldTrouble.RanOut, error);
            return true;
        }

        bool IsLost() => Volatile.Read(ref lostOnce) == 1;

        TimeSpan DueIn(DateTimeOffset end)
        {
            var left = end - time.GetUtcNow();
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        void Lose(HoldTrouble trouble, Exception? error)
        {
            if (Interlocked.Exchange(ref lostOnce, 1) == 1)
                return;

            told(trouble, error);
            try
            {
                lostSource.Cancel();
            }
            catch (AggregateException ex)
            {
                told(HoldTrouble.CancellationFailed, ex);
            }
        }
    }
}

/// <summary>What a <see cref="JobLeaseRenewal"/> or a release of a <see cref="JobRowHold"/> that did not go through came to.</summary>
internal enum HoldTrouble
{
    /// <summary>The database could not answer; the renewal is tried again at the next beat.</summary>
    Retrying,

    /// <summary>The ledger answered that the lease is no longer held. The lease is lost.</summary>
    Refused,

    /// <summary>
    /// No renewal was made before the lease's end, or none could be after a failed one; on the second, the
    /// error is that failure's. The lease is lost.
    /// </summary>
    RanOut,

    /// <summary>The renewal failed in a way that is not tried again. The lease is lost.</summary>
    Broken,

    /// <summary>The database could not release the row. The row frees itself when the lease ends.</summary>
    ReleaseFailed,

    /// <summary>A callback on the lost token threw. The lease is lost all the same.</summary>
    CancellationFailed,
}
