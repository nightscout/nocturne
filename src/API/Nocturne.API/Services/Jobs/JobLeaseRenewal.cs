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
/// since the row is claimable by another run from its end. The lost source is cancelled when the ledger
/// answers that the lease is no longer held, when the lease's end passes with no renewal, or when a renewal
/// fails any other way; the holder must then write nothing more, since another run may hold the row by then.
/// </remarks>
internal static class JobLeaseRenewal
{
    /// <summary>
    /// Renews <paramref name="lease"/>, held until <paramref name="heldUntil"/>, to <paramref name="leaseLength"/>
    /// past each beat, every <paramref name="beat"/> until <paramref name="ct"/>, cancelling
    /// <paramref name="lostSource"/> once it is lost. <paramref name="told"/> hears of every renewal that did
    /// not extend the lease, with the error when there was one. Never throws.
    /// </summary>
    internal static async Task RunAsync(
        IJobLedger ledger, JobLease lease, DateTimeOffset heldUntil, TimeSpan beat, TimeSpan leaseLength, TimeProvider time,
        Action<HoldTrouble, Exception?> told, CancellationTokenSource lostSource, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(beat, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (time.GetUtcNow() >= heldUntil)
                {
                    await LoseAsync(HoldTrouble.RanOut, null);
                    return;
                }

                try
                {
                    var until = time.GetUtcNow() + leaseLength;
                    if (!await ledger.ExtendLeaseAsync(lease, until, ct))
                    {
                        await LoseAsync(HoldTrouble.Refused, null);
                        return;
                    }

                    heldUntil = until;
                }
                catch (DbException ex) when (!ct.IsCancellationRequested)
                {
                    if (await RetryAsync(ex))
                        return;
                }
                catch (TimeoutException ex) when (!ct.IsCancellationRequested)
                {
                    if (await RetryAsync(ex))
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
                await LoseAsync(HoldTrouble.Broken, ex);
        }

        async Task<bool> RetryAsync(Exception error)
        {
            told(HoldTrouble.Retrying, error);
            if (time.GetUtcNow() + beat <= heldUntil)
                return false;

            await LoseAsync(HoldTrouble.RanOut, null);
            return true;
        }

        async Task LoseAsync(HoldTrouble trouble, Exception? error)
        {
            told(trouble, error);
            try
            {
                await lostSource.CancelAsync();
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

    /// <summary>The lease's end passed with no renewal. The lease is lost.</summary>
    RanOut,

    /// <summary>The renewal failed in a way that is not tried again. The lease is lost.</summary>
    Broken,

    /// <summary>The database could not release the row. The row frees itself when the lease ends.</summary>
    ReleaseFailed,

    /// <summary>A callback on the lost token threw. The lease is lost all the same.</summary>
    CancellationFailed,
}
