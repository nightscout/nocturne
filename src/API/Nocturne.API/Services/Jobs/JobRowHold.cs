using System.Data.Common;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.Jobs;

/// <summary>
/// A tenant's ledger row of a job held outside <see cref="JobScheduler"/> (<see cref="IJobLedger.TryHoldAsync"/>),
/// so no scheduled run of it, and no other holder, starts while the holder works. It is renewed every
/// <see cref="Renewal"/> until disposed, which releases it with its due time and history as they were.
/// </summary>
/// <remarks>
/// <see cref="Lost"/> is cancelled by <see cref="JobLeaseRenewal"/> once the lease is lost. A release the
/// database cannot answer is reported as <see cref="HoldTrouble.ReleaseFailed"/> and does not replace the
/// holder's result.
/// </remarks>
internal sealed class JobRowHold : IAsyncDisposable
{
    internal static readonly TimeSpan LeaseLength = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan Renewal = TimeSpan.FromMinutes(1);

    private readonly IJobLedger _ledger;
    private readonly JobLease _lease;
    private readonly CancellationTokenSource _lost = new();
    private readonly CancellationTokenSource _renewal = new();
    private readonly Action<HoldTrouble, Exception?> _told;
    private readonly Task _renewing;

    private JobRowHold(
        IJobLedger ledger, JobLease lease, DateTimeOffset heldUntil, TimeProvider time, Action<HoldTrouble, Exception?> told)
    {
        _ledger = ledger;
        _lease = lease;
        _told = told;
        _renewing = JobLeaseRenewal.RunAsync(ledger, lease, heldUntil, Renewal, LeaseLength, time, told, _lost, _renewal.Token);
    }

    /// <summary>Cancelled once the lease is lost.</summary>
    public CancellationToken Lost => _lost.Token;

    /// <summary>
    /// Holds the tenant's row of <paramref name="job"/>. <paramref name="told"/> hears of every renewal that
    /// did not extend the lease, of a callback on the lost token that threw, and of a release that failed, with
    /// the error when there was one.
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
    /// Stops the renewal and releases the row. Neither a renewal's failure nor a release the database cannot
    /// answer surfaces here: the latter goes to the callback.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _renewal.CancelAsync();
        await _renewing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await _ledger.ReleaseAsync(_lease, CancellationToken.None);
        }
        catch (DbException ex)
        {
            _told(HoldTrouble.ReleaseFailed, ex);
        }
        catch (TimeoutException ex)
        {
            _told(HoldTrouble.ReleaseFailed, ex);
        }
        finally
        {
            _renewal.Dispose();
            _lost.Dispose();
        }
    }
}
