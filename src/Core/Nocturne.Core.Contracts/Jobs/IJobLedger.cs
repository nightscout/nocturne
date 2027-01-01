using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.Core.Contracts.Jobs;

/// <summary>
/// <c>job_ledger</c>: one row per job and tenant (or per job, for a platform job) holding when it
/// is next due, who holds its lease, how its last runs went and where it resumes.
/// </summary>
/// <remarks>
/// <para>
/// A platform table read and written across tenants: it has no tenant policy, and a row holds
/// scheduling state and a <see cref="JobCursor"/>, no health data.
/// </para>
/// <para>
/// A row is due when <c>next_due_at</c> has passed and no unexpired lease is on it; a null
/// <c>next_due_at</c> is never due again. Claiming a row takes its lease, so replicas share one
/// ledger without running a row twice, and a row whose holder died is claimable once the lease
/// expires. Each claim of a row stores a token of its own in <c>lease_holder</c>
/// (<see cref="JobLease.Holder"/>), and every write after the claim matches on it, so it changes
/// nothing once any other claim, the same process's included, has the row.
/// </para>
/// </remarks>
public interface IJobLedger
{
    /// <summary>
    /// Leases up to <paramref name="limit"/> due rows of <paramref name="jobs"/> until
    /// <paramref name="leaseUntil"/>, earliest due first, skipping rows another claim has locked. Each
    /// job maps to its group's room, and <paramref name="groups"/> maps each job to its group: no more
    /// rows of one group's jobs together than that room, which every job of the group maps to alike. A
    /// job missing from <paramref name="groups"/> is a group of its own. A row of a job in
    /// <paramref name="activeTenantsOnly"/> whose tenant is inactive is not claimed. Each lease's token
    /// is <paramref name="holder"/> and a suffix unique to the claim.
    /// </summary>
    Task<IReadOnlyList<JobLease>> ClaimDueAsync(
        string holder,
        IReadOnlyDictionary<string, int> jobs,
        IReadOnlyDictionary<string, string> groups,
        IReadOnlySet<string> activeTenantsOnly,
        int limit,
        DateTimeOffset now,
        DateTimeOffset leaseUntil,
        CancellationToken ct);

    /// <summary>Extends <paramref name="lease"/> while it is still held; false when it is not.</summary>
    Task<bool> ExtendLeaseAsync(JobLease lease, DateTimeOffset leaseUntil, CancellationToken ct);

    /// <summary>
    /// Records a successful run of <paramref name="lease"/>: the cursor and next due time (both null
    /// for a finished job), with the failure count cleared and the lease released. A request made while
    /// the run held the row is kept as <see cref="RequestAsync(string, Guid?, TimeSpan, CancellationToken)"/>
    /// rules: a deferral always, an immediate request when it is earlier than <paramref name="nextDueAt"/>.
    /// </summary>
    Task CompleteAsync(
        JobLease lease, DateTimeOffset completedAt, JobCursor? cursor, DateTimeOffset? nextDueAt, CancellationToken ct);

    /// <summary>
    /// Records a failed run: one more attempt, <paramref name="error"/>, due again at
    /// <paramref name="retryAt"/>, cursor kept, lease released. A null <paramref name="retryAt"/> gives the row
    /// up: it is not due again until requested. A request made while the run held the row is kept as
    /// <see cref="RequestAsync(string, Guid?, TimeSpan, CancellationToken)"/> rules: a deferral always, an
    /// immediate request when it is earlier than <paramref name="retryAt"/> or the row is given up.
    /// </summary>
    Task FailAsync(JobLease lease, string error, DateTimeOffset? retryAt, CancellationToken ct);

    /// <summary>Releases the lease and changes nothing else, so the row is claimable at once.</summary>
    Task ReleaseAsync(JobLease lease, CancellationToken ct);

    /// <summary>
    /// Leases the row of <paramref name="job"/> for <paramref name="tenantId"/> until
    /// <paramref name="leaseUntil"/>, due or not, so no claim runs it meanwhile; null when a lease is
    /// live on it or it has no row. Its due time and run history are left as they are, so
    /// <see cref="ReleaseAsync"/> gives it back unchanged. The lease's <see cref="JobLease.DueAt"/> is
    /// the row's due time, or now when it has none.
    /// </summary>
    Task<JobLease?> TryHoldAsync(string holder, string job, Guid tenantId, DateTimeOffset leaseUntil, CancellationToken ct);

    /// <summary>
    /// Adds a row for every tenant that has none for <paramref name="job"/>, due at
    /// <paramref name="dueAt"/> plus the tenant's <see cref="JobPhase"/> within <paramref name="spread"/>.
    /// </summary>
    Task EnrolPerTenantAsync(string job, DateTimeOffset dueAt, TimeSpan spread, CancellationToken ct);

    /// <summary>Adds the platform row of <paramref name="job"/>, due at <paramref name="dueAt"/>, if it has none.</summary>
    Task EnrolPlatformAsync(string job, DateTimeOffset dueAt, CancellationToken ct);

    /// <summary>
    /// Makes each row of <paramref name="job"/> that waits for a later time due at <paramref name="now"/>. A finished row
    /// and one under a lease keep theirs.
    /// </summary>
    Task BringForwardAsync(string job, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Makes the row of <paramref name="job"/> for <paramref name="tenantId"/> (null for the platform
    /// row) due now, adding it if absent, a finished row included; a row due sooner keeps its time.
    /// A request made during a run is honoured when the run completes or fails.
    /// </summary>
    Task RequestAsync(string job, Guid? tenantId, CancellationToken ct) => RequestAsync(job, tenantId, TimeSpan.Zero, ct);

    /// <summary>
    /// With a positive <paramref name="after"/>, defers the row: it is due <paramref name="after"/>
    /// from now whatever time it held or a run left pending, so it runs no sooner than that after the
    /// last such request; an immediate request after it brings it forward again. With zero, it is
    /// <see cref="RequestAsync(string, Guid?, CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// A delayed request overrides even an immediate one pending from earlier in the same run: the
    /// ledger does not store which kind a pending time came from, and an earlier delayed request whose
    /// delay passed during a long run looks the same as an immediate one, so keeping it would start
    /// the sync seconds after the last write. The settled sync picks up the immediate request's data
    /// a little later, the lesser harm.
    /// </remarks>
    Task RequestAsync(string job, Guid? tenantId, TimeSpan after, CancellationToken ct);

    /// <summary>
    /// Up to <paramref name="limit"/> rows, those whose last run failed first, for the platform admin view.
    /// </summary>
    Task<JobLedgerListing> ListAsync(int limit, CancellationToken ct);

    /// <summary>
    /// How many rows' last run failed, leaving out inactive tenants' rows: a job that skips inactive
    /// tenants does not run such a row again until the tenant is active, so its failure is not current.
    /// </summary>
    Task<int> CountFailingAsync(CancellationToken ct);

    /// <summary>
    /// Whether <paramref name="job"/> has a row for <paramref name="tenantId"/> (null for the platform row)
    /// that is still to run: due, leased or waiting, rather than finished. A job with no row is not pending.
    /// </summary>
    Task<bool> IsPendingAsync(string job, Guid? tenantId, CancellationToken ct);

    /// <summary>The row of <paramref name="job"/> for <paramref name="tenantId"/> (null for the platform row), or null when it has none.</summary>
    Task<JobLedgerEntry?> FindAsync(string job, Guid? tenantId, CancellationToken ct);
}

/// <summary>A row <see cref="IJobLedger.ClaimDueAsync"/> leased.</summary>
/// <param name="Id">The row's id.</param>
/// <param name="Job">The job's name in the ledger.</param>
/// <param name="Tenant">The row's tenant, or null for a platform row.</param>
/// <param name="Cursor">Where an earlier run stopped, or null to start from the beginning.</param>
/// <param name="Attempts">How many runs in a row have failed.</param>
/// <param name="DueAt">The row's due time when it was claimed.</param>
/// <param name="Holder">The claim's token in <c>lease_holder</c>.</param>
public sealed record JobLease(
    Guid Id, string Job, TenantContext? Tenant, JobCursor? Cursor, int Attempts, DateTimeOffset DueAt, string Holder);

/// <summary>
/// A page of <see cref="IJobLedger.ListAsync"/>. <paramref name="Capped"/> when the ledger holds more
/// rows than <paramref name="Rows"/>.
/// </summary>
public sealed record JobLedgerListing(IReadOnlyList<JobLedgerEntry> Rows, bool Capped);

/// <summary>A <c>job_ledger</c> row, without its cursor.</summary>
public sealed record JobLedgerEntry(
    Guid Id,
    string Job,
    Guid? TenantId,
    DateTimeOffset? LastStartedAt,
    DateTimeOffset? LastCompletedAt,
    DateTimeOffset? NextDueAt,
    string? LeaseHolder,
    DateTimeOffset? LeaseUntil,
    int Attempts,
    string? LastError);
