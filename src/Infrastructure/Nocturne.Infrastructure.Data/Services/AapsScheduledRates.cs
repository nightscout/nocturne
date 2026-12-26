using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Npgsql;
using NpgsqlTypes;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// Gives the temp basals of AAPS that were stored without a scheduled rate the one its pump reported
/// (<see cref="AapsPumpReport.ScheduledBasalRate"/>) in the status nearest to their start (<see cref="RateFor"/>).
/// </summary>
/// <remarks>
/// <para>
/// A temp basal with no such status keeps no scheduled rate, and a reader takes the rate of the profile: that one is
/// not stored, as it would read as reported by the pump. A temp basal set by percent has its scheduled rate from the
/// percent, a suspend and a record of the schedule replace none, and a rate already stored stays.
/// </para>
/// <para>
/// Each temp basal is written only if its <c>sys_updated_at</c> is the one it was read with, so an upload that rewrote it
/// meanwhile stands. <c>sys_updated_at</c> is left alone, so v3 history does not resend the rows.
/// </para>
/// </remarks>
public static class AapsScheduledRates
{
    private static readonly TimeSpan Window = TempBasalOriginCorroborator.Window;

    /// <summary>
    /// An AAPS temp basal <c>b</c> that takes a rate. An older row, or one uploaded over v1, names AAPS only by the
    /// <c>openaps://</c> device, which an OpenAPS rig names too; that one has statuses of its own, which know no rate.
    /// </summary>
    private const string TakesRate = """
        b.scheduled_rate IS NULL AND b.percent IS NULL AND b.origin NOT IN ('Suspended', 'Scheduled')
          AND (lower(b.app) = 'aaps' OR lower(b.device) LIKE 'openaps://%')
        """;

    private static readonly string WrittenHoursSql = LiveRows.Expand($"""
        SELECT date_bin('1 hour', b.start_timestamp, 'epoch'::timestamptz) AS hour
        FROM temp_basals b
        WHERE LIVE_ROWS(b) AND b.sys_updated_at > @after AND b.sys_updated_at <= @through AND {TakesRate}
        UNION
        SELECT date_bin('1 hour', p.timestamp, 'epoch'::timestamptz)
        FROM pump_snapshots p
        WHERE LIVE_ROWS(p) AND p.sys_updated_at > @after AND p.sys_updated_at <= @through
          AND jsonb_exists(p.additional_properties, '{PumpStoredColumns.BaseBasalRateName}')
        ORDER BY hour
        """,
        // Stryker disable once String : the tenant parameter name is read only by Postgres, which the integration tests exercise and Stryker.NET does not run
        "@tenant",
        "b", "p");

    private static readonly string ReportPageSql = LiveRows.Expand("""
        SELECT p.id, p.timestamp, p.additional_properties::text, p.sys_updated_at
        FROM pump_snapshots p
        WHERE LIVE_ROWS(p)
          AND p.scheduled_basal_rate IS NULL AND p.active_profile_name IS NULL AND p.last_pump_contact_at IS NULL
          AND p.timestamp >= @from AND p.timestamp <= @to
          AND (p.timestamp, p.id) > (@after_at, @after_id)
        ORDER BY p.timestamp, p.id
        LIMIT @size
        """,
        // Stryker disable once String : the tenant parameter name is read only by Postgres, which the integration tests exercise and Stryker.NET does not run
        "@tenant",
        "p");

    private static readonly string WriteReportsSql = LiveRows.Expand("""
        UPDATE pump_snapshots p
        SET scheduled_basal_rate = u.rate, active_profile_name = u.profile, last_pump_contact_at = u.contact
        FROM unnest(@ids, @rates, @profiles, @contacts, @read_at) AS u(id, rate, profile, contact, read_at)
        WHERE p.id = u.id AND LIVE_ROWS(p) AND p.sys_updated_at = u.read_at
        """,
        // Stryker disable once String : the tenant parameter name is read only by Postgres, which the integration tests exercise and Stryker.NET does not run
        "@tenant",
        "p");

    /// <summary>
    /// Every temp basal of the page, with whether it takes a rate: no index covers <see cref="TakesRate"/>, so a page of
    /// only those that do reads a whole history without AAPS in one statement.
    /// </summary>
    private static readonly string TempPageSql = LiveRows.Expand($"""
        SELECT b.id, b.start_timestamp, b.device, b.sys_updated_at,
               COALESCE({TakesRate} AND b.sys_updated_at <= @settled, false)
        FROM temp_basals b
        WHERE LIVE_ROWS(b)
          AND b.start_timestamp >= @from AND b.start_timestamp <= @to
          AND (b.start_timestamp, b.id) > (@after_at, @after_id)
        ORDER BY b.start_timestamp, b.id
        LIMIT @size
        """,
        // Stryker disable once String : the tenant parameter name is read only by Postgres, which the integration tests exercise and Stryker.NET does not run
        "@tenant",
        "b");

    private static readonly string NearbyReportsSql = LiveRows.Expand("""
        SELECT DISTINCT ON (p.id) p.id, p.device, p.timestamp, p.scheduled_basal_rate,
               (p.scheduled_basal_rate IS NOT NULL OR p.active_profile_name IS NOT NULL OR p.last_pump_contact_at IS NOT NULL)
        FROM unnest(@starts) AS w(start)
        JOIN pump_snapshots p ON p.timestamp >= w.start - @window AND p.timestamp <= w.start + @window
        WHERE LIVE_ROWS(p)
          AND p.timestamp >= @from AND p.timestamp <= @to
        ORDER BY p.id
        """,
        // Stryker disable once String : the tenant parameter name is read only by Postgres, which the integration tests exercise and Stryker.NET does not run
        "@tenant",
        "p");

    private static readonly string WriteRatesSql = LiveRows.Expand($"""
        UPDATE temp_basals b
        SET scheduled_rate = u.rate
        FROM unnest(@ids, @rates, @read_at) AS u(id, rate, read_at)
        WHERE b.id = u.id AND LIVE_ROWS(b) AND b.sys_updated_at = u.read_at AND {TakesRate}
        """,
        // Stryker disable once String : the tenant parameter name is read only by Postgres, which the integration tests exercise and Stryker.NET does not run
        "@tenant",
        "b");

    /// <summary>A pump status.</summary>
    /// <param name="Timestamp">The status's time.</param>
    /// <param name="ScheduledRate">The scheduled rate it reported; null when unknown.</param>
    /// <param name="FromAaps">Whether AAPS sent it.</param>
    public readonly record struct Report(DateTime Timestamp, double? ScheduledRate, bool FromAaps);

    /// <summary>What one page did, and where the next one starts; null after the last.</summary>
    public readonly record struct Page(int Written, (DateTime At, Guid Id)? Next);

    /// <summary>
    /// The scheduled rate of a temp basal: that of the status nearest to its start, at most
    /// <see cref="TempBasalOriginCorroborator.Window"/> away, the later of two equally near. Only the statuses of its
    /// loop count (<see cref="TempBasalOriginCorroborator.ProposalsFor"/>), where the one other device is one of AAPS,
    /// and of those one that knows no rate says nothing. Null when none is left.
    /// </summary>
    public static double? RateFor(string? device, DateTime start, IEnumerable<(string? Device, Report Report)> reports)
    {
        var nearby = reports.Where(r => (r.Report.Timestamp - start).Duration() <= Window).ToList();
        if (device is null || nearby.All(r => r.Device != device))
            nearby.RemoveAll(r => !r.Report.FromAaps);
        return TempBasalOriginCorroborator.OfItsLoop(device, nearby).Uploads
            .Where(r => r.ScheduledRate is not null)
            .OrderBy(r => (r.Timestamp - start).Duration())
            .ThenByDescending(r => r.Timestamp)
            .Select(r => r.ScheduledRate)
            .FirstOrDefault();
    }

    /// <summary>
    /// Fills the rates of the tenant's temp basals around what was written after <paramref name="after"/> and up to
    /// <paramref name="through"/>, whether that was the temp basal or the status, and tells
    /// <paramref name="onWritten"/> of each page how many it wrote, so a run that fails later knows what it changed. A
    /// temp basal written after <paramref name="through"/> is left for a later run.
    /// </summary>
    /// <remarks>
    /// What was written is taken by the hour it is dated in, so one upload dated months back looks again only at its own
    /// hour. The statuses there are read first (<see cref="FillReportsPageAsync"/>), since an older version of the API
    /// may have stored them.
    /// </remarks>
    public static async Task FillAroundWritesAsync(
        NocturneDbContext db, Guid tenantId, DateTime after, DateTime through, Action<int> onWritten, int pageSize,
        TimeSpan pauseAfterWrite, TimeSpan pauseAfterRead, CancellationToken ct)
    {
        var hours = await db.ExecuteInTransactionAsync(attemptCt => ReadWrittenHoursAsync(db, tenantId, after, through, attemptCt), ct: ct);
        foreach (var (from, to) in HourSpans.Of(hours, Window, Window))
        {
            await WalkAsync(next => FillReportsPageAsync(db, tenantId, from - Window, to + Window, next, pageSize, ct));
            await WalkAsync(async next =>
            {
                var page = await FillRatesPageAsync(db, tenantId, from, to, through, next, pageSize, ct);
                onWritten(page.Written);
                return page;
            });
        }

        async Task WalkAsync(Func<(DateTime At, Guid Id)?, Task<Page>> fillPage)
        {
            (DateTime At, Guid Id)? next = null;
            while (true)
            {
                var page = await fillPage(next);
                if (page.Next is null)
                    return;
                next = page.Next;
                await Task.Delay(page.Written > 0 ? pauseAfterWrite : pauseAfterRead, ct);
            }
        }
    }

    /// <summary>
    /// Fills the columns of <see cref="AapsPumpReport"/> on one page of the statuses dated from <paramref name="from"/>
    /// to <paramref name="to"/> that have none of them.
    /// </summary>
    public static Task<Page> FillReportsPageAsync(
        NocturneDbContext db, Guid tenantId, DateTime from, DateTime to, (DateTime At, Guid Id)? after, int pageSize,
        CancellationToken ct) =>
        db.ExecuteInTransactionAsync(async attemptCt =>
        {
            var rows = new List<(Guid Id, DateTime At, AapsPumpReport Report, DateTime ReadAt)>(pageSize);
            await using (var command = PageCommand(db, ReportPageSql, tenantId, from, to, after, pageSize))
            await using (var reader = await command.ExecuteReaderAsync(attemptCt))
            {
                while (await reader.ReadAsync(attemptCt))
                {
                    rows.Add((
                        reader.GetGuid(0),
                        reader.GetDateTime(1),
                        PumpStoredColumns.AapsReportOf(V4RecordHeaderMapper.ReadAdditionalProperties(
                            reader.IsDBNull(2) ? null : reader.GetString(2))),
                        reader.GetDateTime(3)));
                }
            }

            var filled = rows.Where(r => r.Report != default).ToList();
            var written = filled.Count == 0 ? 0 : await WriteReportsAsync(db, tenantId, filled, attemptCt);
            return new Page(written, rows.Count < pageSize ? null : (rows[^1].At, rows[^1].Id));
        }, ct: ct);

    private static async Task<int> WriteReportsAsync(
        NocturneDbContext db, Guid tenantId, List<(Guid Id, DateTime At, AapsPumpReport Report, DateTime ReadAt)> filled,
        CancellationToken ct)
    {
        await using var command = db.TenantCommand(WriteReportsSql);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("ids", filled.Select(r => r.Id).ToArray());
        command.Parameters.Add(new NpgsqlParameter("rates", NpgsqlDbType.Array | NpgsqlDbType.Double)
        {
            Value = filled.Select(r => r.Report.ScheduledBasalRate).ToArray(),
        });
        command.Parameters.Add(new NpgsqlParameter("profiles", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = filled.Select(r => r.Report.ActiveProfileName).ToArray(),
        });
        command.Parameters.Add(new NpgsqlParameter("contacts", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz)
        {
            Value = filled.Select(r => r.Report.LastContactAt).ToArray(),
        });
        command.Parameters.AddWithValue("read_at", filled.Select(r => r.ReadAt).ToArray());
        return await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Fills the scheduled rate on one page of the temp basals that start from <paramref name="from"/> to
    /// <paramref name="to"/> and were written up to <paramref name="settledBy"/>.
    /// </summary>
    public static Task<Page> FillRatesPageAsync(
        NocturneDbContext db, Guid tenantId, DateTime from, DateTime to, DateTime settledBy, (DateTime At, Guid Id)? after,
        int pageSize, CancellationToken ct) =>
        db.ExecuteInTransactionAsync(async attemptCt =>
        {
            var rows = new List<(Guid Id, DateTime Start, string? Device, DateTime ReadAt)>();
            var (read, last) = (0, default((DateTime At, Guid Id)));
            await using (var command = PageCommand(db, TempPageSql, tenantId, from, to, after, pageSize))
            {
                command.Parameters.AddWithValue("settled", settledBy);
                await using var reader = await command.ExecuteReaderAsync(attemptCt);
                while (await reader.ReadAsync(attemptCt))
                {
                    read++;
                    last = (reader.GetDateTime(1), reader.GetGuid(0));
                    if (reader.GetBoolean(4))
                        rows.Add((last.Id, last.At, reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetDateTime(3)));
                }
            }

            (DateTime At, Guid Id)? next = read < pageSize ? null : last;
            if (rows.Count == 0)
                return new Page(0, next);

            var reports = await ReadNearbyReportsAsync(db, tenantId, [.. rows.Select(r => r.Start)], attemptCt);
            var rated = rows
                .Select(row => (Row: row, Rate: RateFor(row.Device, row.Start, reports)))
                .Where(r => r.Rate is not null)
                .ToList();
            var written = 0;
            if (rated.Count > 0)
            {
                await using var write = db.TenantCommand(WriteRatesSql);
                write.Parameters.AddWithValue("tenant", tenantId);
                write.Parameters.AddWithValue("ids", rated.Select(r => r.Row.Id).ToArray());
                write.Parameters.AddWithValue("rates", rated.Select(r => r.Rate!.Value).ToArray());
                write.Parameters.AddWithValue("read_at", rated.Select(r => r.Row.ReadAt).ToArray());
                written = await write.ExecuteNonQueryAsync(attemptCt);
            }

            return new Page(written, next);
        }, ct: ct);

    private static async Task<List<DateTime>> ReadWrittenHoursAsync(
        NocturneDbContext db, Guid tenantId, DateTime after, DateTime through, CancellationToken ct)
    {
        await using var command = db.TenantCommand(WrittenHoursSql);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("after", after);
        command.Parameters.AddWithValue("through", through);
        var hours = new List<DateTime>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            hours.Add(reader.GetDateTime(0));
        return hours;
    }

    /// <summary>The pump statuses within the window of any of <paramref name="starts"/>, which are ascending.</summary>
    private static async Task<List<(string? Device, Report Report)>> ReadNearbyReportsAsync(
        NocturneDbContext db, Guid tenantId, DateTime[] starts, CancellationToken ct)
    {
        await using var command = db.TenantCommand(NearbyReportsSql);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("starts", starts);
        command.Parameters.AddWithValue("window", Window);
        command.Parameters.AddWithValue("from", starts[0] - Window);
        command.Parameters.AddWithValue("to", starts[^1] + Window);
        var reports = new List<(string? Device, Report Report)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            reports.Add((
                reader.IsDBNull(1) ? null : reader.GetString(1),
                new Report(reader.GetDateTime(2), reader.IsDBNull(3) ? null : reader.GetDouble(3), reader.GetBoolean(4))));
        }

        return reports;
    }

    private static NpgsqlCommand PageCommand(
        NocturneDbContext db, string sql, Guid tenantId, DateTime from, DateTime to, (DateTime At, Guid Id)? after, int pageSize)
    {
        var command = db.TenantCommand(sql);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("from", from);
        command.Parameters.AddWithValue("to", to);
        command.Parameters.AddWithValue("after_at", after?.At ?? DateTime.UnixEpoch);
        command.Parameters.AddWithValue("after_id", after?.Id ?? Guid.Empty);
        command.Parameters.AddWithValue("size", pageSize);
        return command;
    }
}
