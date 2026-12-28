using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Npgsql;
using NpgsqlTypes;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IJobLedger"/> over <c>job_ledger</c>, one platform context per call, each write one
/// statement.
/// </summary>
/// <remarks>Registered transient, like the factory it holds.</remarks>
public class JobLedgerRepository : IJobLedger
{
    /// <summary>
    /// A UUIDv7 built in SQL, for rows inserted from a <c>SELECT</c>: PostgreSQL 17 has no
    /// <c>uuidv7()</c>.
    /// </summary>
    private const string UuidV7 = """
        encode(set_bit(set_bit(
            overlay(uuid_send(gen_random_uuid())
                    placing substring(int8send((extract(epoch from clock_timestamp()) * 1000)::bigint) from 3)
                    from 1 for 6),
            52, 1), 53, 1), 'hex')::uuid
        """;

    private const string ClaimSql = """
        WITH claimed AS (
            UPDATE job_ledger
            SET lease_holder = @holder || ':' || gen_random_uuid(), lease_until = @until, last_started_at = @now
            WHERE id IN (
                SELECT ranked.id
                FROM (
                    SELECT due.id, due.next_due_at, j.cap,
                           row_number() OVER (PARTITION BY j.grp ORDER BY due.next_due_at) AS in_group
                    FROM unnest(@jobs, @caps, @groups, @active_only) AS j(job, cap, grp, active_only)
                    CROSS JOIN LATERAL (
                        SELECT l.id, l.next_due_at FROM job_ledger l
                        WHERE l.job = j.job AND l.next_due_at <= @now AND (l.lease_until IS NULL OR l.lease_until < @now)
                          AND NOT (j.active_only AND EXISTS (SELECT 1 FROM tenants t WHERE t.id = l.tenant_id AND NOT t.is_active))
                        ORDER BY l.next_due_at
                        LIMIT j.cap
                        FOR UPDATE SKIP LOCKED) due) ranked
                WHERE ranked.in_group <= ranked.cap
                ORDER BY ranked.next_due_at
                LIMIT @limit)
            RETURNING id, job, tenant_id, cursor, attempts, next_due_at, lease_holder)
        SELECT c.id, c.job, c.tenant_id, c.cursor::text, c.attempts, c.next_due_at, c.lease_holder,
               t.slug, t.display_name, t.is_active, t.is_demo
        FROM claimed c LEFT JOIN tenants t ON t.id = c.tenant_id
        """;

    /// <remarks>
    /// A row whose <c>next_due_at</c> is not the one it was claimed at was requested while the run
    /// held it (<see cref="RequestSql"/>). An immediate request's time is no later than the
    /// completion, so a time after it is a deferral, which is kept whatever the outcome; an immediate
    /// request is kept unless the outcome is due sooner.
    /// </remarks>
    private const string CompleteSql = """
        UPDATE job_ledger
        SET last_completed_at = @completed,
            next_due_at = CASE
                WHEN next_due_at IS DISTINCT FROM @claimed_due
                     AND (next_due_at > @completed OR @next IS NULL OR next_due_at < @next) THEN next_due_at
                ELSE @next END,
            cursor = @cursor::jsonb,
            attempts = 0, last_error = NULL, lease_holder = NULL, lease_until = NULL
        WHERE id = @id AND lease_holder = @holder
        """;

    /// <remarks>A request made during the run is kept as in <see cref="CompleteSql"/>, with the retry as the outcome.</remarks>
    private const string FailSql = """
        UPDATE job_ledger
        SET attempts = attempts + 1, last_error = @error,
            next_due_at = CASE
                WHEN next_due_at IS DISTINCT FROM @claimed_due
                     AND (next_due_at > @failed OR @retry IS NULL OR next_due_at < @retry) THEN next_due_at
                ELSE @retry END,
            lease_holder = NULL, lease_until = NULL
        WHERE id = @id AND lease_holder = @holder
        """;

    private const string ExtendSql = """
        UPDATE job_ledger SET lease_until = @until WHERE id = @id AND lease_holder = @holder
        """;

    /// <remarks>
    /// Leaves <c>last_started_at</c> and <c>next_due_at</c> alone, so a request made meanwhile is kept
    /// as <see cref="RequestSql"/> rules and the release changes no due time.
    /// </remarks>
    private const string HoldSql = """
        WITH held AS (
            UPDATE job_ledger
            SET lease_holder = @holder || ':' || gen_random_uuid(), lease_until = @until
            WHERE job = @job AND tenant_id = @tenant AND (lease_until IS NULL OR lease_until < @now)
            RETURNING id, job, tenant_id, cursor, attempts, next_due_at, lease_holder)
        SELECT h.id, h.job, h.tenant_id, h.cursor::text, h.attempts, h.next_due_at, h.lease_holder,
               t.slug, t.display_name, t.is_active, t.is_demo
        FROM held h JOIN tenants t ON t.id = h.tenant_id
        """;

    private const string ReleaseSql = """
        UPDATE job_ledger SET lease_holder = NULL, lease_until = NULL WHERE id = @id AND lease_holder = @holder
        """;

    /// <remarks>The offset is <see cref="JobPhase.Of"/>, worked out in SQL.</remarks>
    private static readonly string EnrolPerTenantSql = $"""
        INSERT INTO job_ledger (id, job, tenant_id, next_due_at, attempts)
        SELECT {UuidV7}, @job, t.id,
               @due + ('x' || left(encode(sha256(convert_to(@job || ':' || t.id::text, 'UTF8')), 'hex'), 8))::bit(32)::bigint
                      * @spread_ms / 4294967296 * interval '1 millisecond',
               0
        FROM tenants t
        WHERE NOT EXISTS (SELECT 1 FROM job_ledger j WHERE j.job = @job AND j.tenant_id = t.id)
        ON CONFLICT DO NOTHING
        """;

    private const string EnrolPlatformSql = """
        INSERT INTO job_ledger (id, job, tenant_id, next_due_at, attempts)
        VALUES (@id, @job, NULL, @due, 0)
        ON CONFLICT DO NOTHING
        """;

    /// <remarks>
    /// The rule is <see cref="IJobLedger.RequestAsync(string, Guid?, TimeSpan, CancellationToken)"/>.
    /// A leased row's time marks a request for <see cref="CompleteSql"/> and <see cref="FailSql"/>,
    /// whether or not the lease has run out: a holder past its lease may still be finishing, and its
    /// write still lands while no other claim has the row. A request is pending when that time is
    /// after <c>last_started_at</c>, the claim; with none pending, an immediate request takes now.
    /// </remarks>
    private const string RequestSql = """
        INSERT INTO job_ledger (id, job, tenant_id, next_due_at, attempts)
        VALUES (@id, @job, @tenant, @due, 0)
        ON CONFLICT (job, tenant_id) DO UPDATE
        SET next_due_at = CASE
            WHEN EXCLUDED.next_due_at > @now THEN EXCLUDED.next_due_at
            WHEN job_ledger.lease_holder IS NULL
                THEN LEAST(COALESCE(job_ledger.next_due_at, 'infinity'), EXCLUDED.next_due_at)
            WHEN job_ledger.next_due_at > job_ledger.last_started_at
                THEN LEAST(job_ledger.next_due_at, EXCLUDED.next_due_at)
            ELSE EXCLUDED.next_due_at END
        """;

    private static readonly JsonSerializerOptions CursorJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly INocturneDbContextFactory _contexts;
    private readonly TimeProvider _time;

    public JobLedgerRepository(INocturneDbContextFactory contexts, TimeProvider time)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<JobLease>> ClaimDueAsync(
        string holder,
        IReadOnlyDictionary<string, int> jobs,
        IReadOnlyDictionary<string, string> groups,
        IReadOnlySet<string> activeTenantsOnly,
        int limit,
        DateTimeOffset now,
        DateTimeOffset leaseUntil,
        CancellationToken ct)
    {
        var claimable = jobs.Where(j => j.Value > 0).ToList();
        if (limit <= 0 || claimable.Count == 0)
            return [];

        await using var db = await _contexts.CreatePlatformAsync(ct);
        await using var command = await CommandAsync(db, ClaimSql, ct);
        command.Parameters.Add(Text("holder", holder));
        command.Parameters.Add(Timestamp("until", leaseUntil));
        command.Parameters.Add(Timestamp("now", now));
        command.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = limit });
        command.Parameters.Add(new NpgsqlParameter("jobs", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = claimable.Select(j => j.Key).ToArray() });
        command.Parameters.Add(new NpgsqlParameter("caps", NpgsqlDbType.Array | NpgsqlDbType.Integer)
        {
            Value = claimable.Select(j => Math.Min(j.Value, limit)).ToArray(),
        });
        command.Parameters.Add(new NpgsqlParameter("groups", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = claimable.Select(j => groups.GetValueOrDefault(j.Key, j.Key)).ToArray(),
        });
        command.Parameters.Add(new NpgsqlParameter("active_only", NpgsqlDbType.Array | NpgsqlDbType.Boolean)
        {
            Value = claimable.Select(j => activeTenantsOnly.Contains(j.Key)).ToArray(),
        });

        var leases = new List<JobLease>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            leases.Add(ReadLease(reader, now));

        return leases;
    }

    /// <inheritdoc/>
    public async Task<bool> ExtendLeaseAsync(JobLease lease, DateTimeOffset leaseUntil, CancellationToken ct) =>
        await ExecuteAsync(ExtendSql, ct, Id(lease.Id), Text("holder", lease.Holder), Timestamp("until", leaseUntil)) > 0;

    /// <inheritdoc/>
    public Task CompleteAsync(
        JobLease lease, DateTimeOffset completedAt, JobCursor? cursor, DateTimeOffset? nextDueAt, CancellationToken ct) =>
        ExecuteAsync(
            CompleteSql,
            ct,
            Id(lease.Id),
            Text("holder", lease.Holder),
            Timestamp("claimed_due", lease.DueAt),
            Timestamp("completed", completedAt),
            Timestamp("next", nextDueAt),
            Text("cursor", cursor is null ? null : JsonSerializer.Serialize(cursor, CursorJson)));

    /// <inheritdoc/>
    public Task FailAsync(JobLease lease, string error, DateTimeOffset? retryAt, CancellationToken ct) =>
        ExecuteAsync(
            FailSql,
            ct,
            Id(lease.Id),
            Text("holder", lease.Holder),
            Timestamp("claimed_due", lease.DueAt),
            Text("error", error),
            Timestamp("failed", _time.GetUtcNow()),
            Timestamp("retry", retryAt));

    /// <inheritdoc/>
    public Task ReleaseAsync(JobLease lease, CancellationToken ct) =>
        ExecuteAsync(ReleaseSql, ct, Id(lease.Id), Text("holder", lease.Holder));

    /// <inheritdoc/>
    public async Task<JobLease?> TryHoldAsync(
        string holder, string job, Guid tenantId, DateTimeOffset leaseUntil, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        await using var db = await _contexts.CreatePlatformAsync(ct);
        await using var command = await CommandAsync(db, HoldSql, ct);
        command.Parameters.Add(Text("holder", holder));
        command.Parameters.Add(Text("job", job));
        command.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = tenantId });
        command.Parameters.Add(Timestamp("until", leaseUntil));
        command.Parameters.Add(Timestamp("now", now));

        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadLease(reader, now) : null;
    }

    /// <summary>
    /// A lease from a row of <see cref="ClaimSql"/> or <see cref="HoldSql"/>, due at
    /// <paramref name="dueIfUnset"/> when the row has no due time.
    /// </summary>
    private static JobLease ReadLease(NpgsqlDataReader reader, DateTimeOffset dueIfUnset) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.IsDBNull(2)
            ? null
            : new TenantContext(
                reader.GetGuid(2), reader.GetString(7), reader.GetString(8), reader.GetBoolean(9), reader.GetBoolean(10)),
        reader.IsDBNull(3) ? null : JsonSerializer.Deserialize<JobCursor>(reader.GetString(3), CursorJson),
        reader.GetInt32(4),
        reader.IsDBNull(5) ? dueIfUnset : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc)),
        reader.GetString(6));

    /// <inheritdoc/>
    public Task EnrolPerTenantAsync(string job, DateTimeOffset dueAt, TimeSpan spread, CancellationToken ct) =>
        ExecuteAsync(
            EnrolPerTenantSql,
            ct,
            Text("job", job),
            Timestamp("due", dueAt),
            new NpgsqlParameter("spread_ms", NpgsqlDbType.Bigint) { Value = Math.Max(0L, (long)spread.TotalMilliseconds) });

    /// <inheritdoc/>
    public Task EnrolPlatformAsync(string job, DateTimeOffset dueAt, CancellationToken ct) =>
        ExecuteAsync(EnrolPlatformSql, ct, Id(Guid.CreateVersion7()), Text("job", job), Timestamp("due", dueAt));

    /// <inheritdoc/>
    public Task RequestAsync(string job, Guid? tenantId, TimeSpan after, CancellationToken ct) =>
        ExecuteAsync(RequestSql, ct, RequestParameters(job, tenantId, _time.GetUtcNow(), after));

    /// <summary>
    /// An immediate <see cref="RequestAsync(string, Guid?, TimeSpan, CancellationToken)"/> of
    /// <paramref name="job"/> for <paramref name="db"/>'s tenant, written in its open transaction, so the
    /// request commits or rolls back with the write that needs the job. Another provider has no
    /// ledger and requests nothing.
    /// </summary>
    public static Task RequestInTransactionAsync(NocturneDbContext db, string job, CancellationToken ct) =>
        RequestInTransactionAsync(db, job, TimeSpan.Zero, ct);

    /// <summary>
    /// <see cref="RequestInTransactionAsync(NocturneDbContext, string, CancellationToken)"/> with the
    /// <paramref name="after"/> of <see cref="RequestAsync(string, Guid?, TimeSpan, CancellationToken)"/>.
    /// </summary>
    public static Task RequestInTransactionAsync(NocturneDbContext db, string job, TimeSpan after, CancellationToken ct) =>
        db.Database.IsNpgsql()
            ? db.Database.ExecuteSqlRawAsync(RequestSql, RequestParameters(job, db.TenantId, DateTimeOffset.UtcNow, after), ct)
            : Task.CompletedTask;

    private static NpgsqlParameter[] RequestParameters(string job, Guid? tenantId, DateTimeOffset now, TimeSpan after) =>
    [
        Id(Guid.CreateVersion7()),
        Text("job", job),
        new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = (object?)tenantId ?? DBNull.Value },
        Timestamp("now", now),
        Timestamp("due", now + TimeBounds.Longer(after, TimeSpan.Zero)),
    ];

    /// <inheritdoc/>
    public async Task<JobLedgerListing> ListAsync(int limit, CancellationToken ct)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        var rows = await db.JobLedger.AsNoTracking()
            .OrderByDescending(j => j.Attempts > 0).ThenBy(j => j.Job).ThenBy(j => j.TenantId)
            .Take(limit + 1)
            .ToListAsync(ct);
        return new JobLedgerListing(rows.Take(limit).Select(EntryOf).ToList(), rows.Count > limit);
    }

    /// <inheritdoc/>
    public async Task<int> CountFailingAsync(CancellationToken ct)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        return await db.JobLedger.CountAsync(
            j => j.Attempts > 0 && !db.Tenants.Any(t => t.Id == j.TenantId && !t.IsActive),
            ct);
    }

    /// <inheritdoc/>
    public async Task<bool> IsPendingAsync(string job, Guid? tenantId, CancellationToken ct)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        return await db.JobLedger.AnyAsync(Pending(job, tenantId), ct);
    }

    /// <summary>
    /// <see cref="IsPendingAsync"/> for <paramref name="db"/>'s tenant, read in the context's open
    /// transaction, so a request the transaction sees is pending.
    /// </summary>
    public static Task<bool> IsPendingInTransactionAsync(NocturneDbContext db, string job, CancellationToken ct) =>
        db.JobLedger.AnyAsync(Pending(job, db.TenantId), ct);

    /// <summary>
    /// Whether <paramref name="job"/> is finished for <paramref name="db"/>'s tenant, or is to resume from a cursor that
    /// meets <paramref name="reached"/>. A job the tenant has no row of has reached nothing.
    /// </summary>
    public static async Task<bool> HasReachedAsync(
        NocturneDbContext db, string job, Func<JobCursor, bool> reached, CancellationToken ct)
    {
        var row = await db.JobLedger.AsNoTracking()
            .Where(j => j.Job == job && j.TenantId == db.TenantId)
            .Select(j => new { j.NextDueAt, j.Cursor })
            .FirstOrDefaultAsync(ct);
        return row is not null
            && (row.NextDueAt is null
                || (row.Cursor is not null && JsonSerializer.Deserialize<JobCursor>(row.Cursor, CursorJson) is { } cursor && reached(cursor)));
    }

    /// <summary>A row not finished: due, or held by a run whose own due time stays until it completes.</summary>
    private static Expression<Func<JobLedgerEntity, bool>> Pending(string job, Guid? tenantId) =>
        j => j.Job == job && j.TenantId == tenantId && j.NextDueAt != null;

    /// <inheritdoc/>
    public async Task<JobLedgerEntry?> FindAsync(string job, Guid? tenantId, CancellationToken ct)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        var row = await db.JobLedger.AsNoTracking().FirstOrDefaultAsync(j => j.Job == job && j.TenantId == tenantId, ct);
        return row is null ? null : EntryOf(row);
    }

    private static JobLedgerEntry EntryOf(JobLedgerEntity j) => new(
        j.Id,
        j.Job,
        j.TenantId,
        Utc(j.LastStartedAt),
        Utc(j.LastCompletedAt),
        Utc(j.NextDueAt),
        j.LeaseHolder,
        Utc(j.LeaseUntil),
        j.Attempts,
        j.LastError);

    private static DateTimeOffset? Utc(DateTime? at) =>
        at is { } value ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)) : null;

    private async Task<int> ExecuteAsync(string sql, CancellationToken ct, params NpgsqlParameter[] parameters)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        await using var command = await CommandAsync(db, sql, ct);
        command.Parameters.AddRange(parameters);
        return await command.ExecuteNonQueryAsync(ct);
    }

    /// <remarks>
    /// Plain ADO.NET on the context's connection, opened through EF so its interceptors run: the
    /// claim's data-modifying CTE cannot sit in the subquery EF wraps raw SQL in.
    /// </remarks>
    private static async Task<NpgsqlCommand> CommandAsync(NocturneDbContext db, string sql, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        return new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
    }

    private static NpgsqlParameter Id(Guid id) => new("id", NpgsqlDbType.Uuid) { Value = id };

    private static NpgsqlParameter Text(string name, string? value) =>
        new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Timestamp(string name, DateTimeOffset? at) =>
        new(name, NpgsqlDbType.TimestampTz) { Value = (object?)at?.UtcDateTime ?? DBNull.Value };
}
