using System.Data.Common;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Jobs;

/// <summary>
/// A tenant's ledger row of a job held outside <see cref="JobScheduler"/> (<see cref="IJobLedger.TryHoldAsync"/>),
/// so no scheduled run of it, and no other holder, starts while the holder works. It is renewed every
/// <see cref="Renewal"/> until disposed, which releases it with its due time and history as they were.
/// </summary>
/// <remarks>
/// A renewal the database cannot answer (<see cref="DbException"/>, <see cref="TimeoutException"/>) is tried
/// again at the next beat. <see cref="Lost"/> is cancelled when the ledger answers that the lease is no longer
/// held, when the lease's end passes with no renewal, or when a renewal fails any other way; the holder must
/// then write nothing more, since another run may hold the row by then.
/// </remarks>
internal sealed class JobRowHold : IAsyncDisposable
{
    internal static readonly TimeSpan LeaseLength = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan Renewal = TimeSpan.FromMinutes(1);

    private readonly IJobLedger _ledger;
    private readonly JobLease _lease;
    private readonly CancellationTokenSource _lost = new();
    private readonly CancellationTokenSource _renewal = new();
    private readonly Task _renewing;

    private JobRowHold(
        IJobLedger ledger, JobLease lease, DateTimeOffset heldUntil, TimeProvider time, Action<HoldTrouble, Exception?> told)
    {
        _ledger = ledger;
        _lease = lease;
        _renewing = RenewAsync(ledger, lease, heldUntil, time, told, _lost, _renewal.Token);
    }

    /// <summary>Cancelled once the lease is lost.</summary>
    public CancellationToken Lost => _lost.Token;

    /// <summary>
    /// Holds the tenant's row of <paramref name="job"/>. <paramref name="told"/> hears of every renewal that
    /// did not extend the lease, with the error when there was one.
    /// </summary>
    /// <returns>
    /// The hold; or none, busy when another holder has the row, and not busy when the tenant has no row
    /// of <paramref name="job"/>, so no run of it is there to keep off.
    /// </returns>
    public static async Task<(JobRowHold? Hold, bool Busy)> TryAsync(
        IJobLedger ledger, string holder, string job, Guid tenantId, TimeProvider time,
        Action<HoldTrouble, Exception?> told, CancellationToken ct)
    {
        var until = time.GetUtcNow() + LeaseLength;
        if (await ledger.TryHoldAsync(holder, job, tenantId, until, ct) is { } lease)
            return (new JobRowHold(ledger, lease, until, time, told), false);
        return (null, await ledger.FindAsync(job, tenantId, ct) is not null);
    }

    /// <summary>
    /// Renews <paramref name="lease"/>, held until <paramref name="heldUntil"/>, every <see cref="Renewal"/>
    /// until <paramref name="ct"/>, cancelling <paramref name="lostSource"/> once it is lost.
    /// </summary>
    internal static async Task RenewAsync(
        IJobLedger ledger, JobLease lease, DateTimeOffset heldUntil, TimeProvider time,
        Action<HoldTrouble, Exception?> told, CancellationTokenSource lostSource, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Renewal, time);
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
                    var until = time.GetUtcNow() + LeaseLength;
                    if (!await ledger.ExtendLeaseAsync(lease, until, ct))
                    {
                        await LoseAsync(HoldTrouble.Refused, null);
                        return;
                    }

                    heldUntil = until;
                }
                catch (DbException ex) when (!ct.IsCancellationRequested)
                {
                    told(HoldTrouble.Retrying, ex);
                }
                catch (TimeoutException ex) when (!ct.IsCancellationRequested)
                {
                    told(HoldTrouble.Retrying, ex);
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

        async Task LoseAsync(HoldTrouble trouble, Exception? error)
        {
            told(trouble, error);
            await lostSource.CancelAsync();
        }
    }

    /// <summary>Stops the renewal and releases the row. A renewal's own failure never surfaces here.</summary>
    public async ValueTask DisposeAsync()
    {
        await _renewal.CancelAsync();
        await _renewing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _ledger.ReleaseAsync(_lease, CancellationToken.None);
        _renewal.Dispose();
        _lost.Dispose();
    }
}

/// <summary>What a renewal of a <see cref="JobRowHold"/> that did not extend its lease came to.</summary>
internal enum HoldTrouble
{
    /// <summary>The database could not answer; the renewal is tried again at the next beat.</summary>
    Retrying,

    /// <summary>The ledger answered that the lease is no longer held. The hold is lost.</summary>
    Refused,

    /// <summary>The lease's end passed with no renewal. The hold is lost.</summary>
    RanOut,

    /// <summary>The renewal failed in a way that is not tried again. The hold is lost.</summary>
    Broken,
}
