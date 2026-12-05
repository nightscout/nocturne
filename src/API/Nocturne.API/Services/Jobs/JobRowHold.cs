using System.Data.Common;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.Jobs;

/// <summary>
/// A tenant's ledger row of a job held outside <see cref="JobScheduler"/> (<see cref="IJobLedger.TryHoldAsync"/>),
/// so no scheduled run of it, and no other holder, starts while the holder works. It is renewed every
/// <see cref="Renewal"/> until disposed, which releases it with its due time and history as they were.
/// </summary>
/// <remarks>
/// A renewal the ledger refuses or cannot answer ends the hold at once: <see cref="Lost"/> is cancelled,
/// and the holder must write nothing more, since another run may hold the row by then.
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

    private JobRowHold(IJobLedger ledger, JobLease lease, TimeProvider time, Action<string?> lost)
    {
        _ledger = ledger;
        _lease = lease;
        _renewing = RenewAsync(ledger, lease, time, lost, _lost, _renewal.Token);
    }

    /// <summary>Cancelled once the lease could not be renewed.</summary>
    public CancellationToken Lost => _lost.Token;

    /// <summary>
    /// Holds the tenant's row of <paramref name="job"/>. <paramref name="lost"/> is told why the lease was
    /// lost: null when the ledger refused the renewal, else the error.
    /// </summary>
    /// <returns>
    /// The hold; or none, busy when another holder has the row, and not busy when the tenant has no row
    /// of <paramref name="job"/>, so no run of it is there to keep off.
    /// </returns>
    public static async Task<(JobRowHold? Hold, bool Busy)> TryAsync(
        IJobLedger ledger, string holder, string job, Guid tenantId, TimeProvider time, Action<string?> lost,
        CancellationToken ct)
    {
        if (await ledger.TryHoldAsync(holder, job, tenantId, time.GetUtcNow() + LeaseLength, ct) is { } lease)
            return (new JobRowHold(ledger, lease, time, lost), false);
        return (null, await ledger.FindAsync(job, tenantId, ct) is not null);
    }

    /// <summary>Renews <paramref name="lease"/> until <paramref name="ct"/>, cancelling <paramref name="lostSource"/> when a renewal fails.</summary>
    internal static async Task RenewAsync(
        IJobLedger ledger, JobLease lease, TimeProvider time, Action<string?> lost, CancellationTokenSource lostSource,
        CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Renewal, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                if (!await ledger.ExtendLeaseAsync(lease, time.GetUtcNow() + LeaseLength, ct))
                {
                    await LoseAsync(null);
                    return;
                }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (DbException ex)
        {
            await LoseAsync(ex.Message);
        }
        catch (TimeoutException ex)
        {
            await LoseAsync(ex.Message);
        }

        async Task LoseAsync(string? reason)
        {
            lost(reason);
            await lostSource.CancelAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _renewal.CancelAsync();
        await _renewing;
        await _ledger.ReleaseAsync(_lease, CancellationToken.None);
        _renewal.Dispose();
        _lost.Dispose();
    }
}
