using Npgsql;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>Seeds the rows a plan test explains a read over. The capture and explain are <see cref="QueryPlans"/>.</summary>
public static class PlanTestSupport
{
    /// <summary>
    /// Inserts <paramref name="rows"/> rows of <paramref name="values"/> for a new <paramref name="tenant"/>,
    /// then analyses <paramref name="table"/>, or with <paramref name="analysed"/> false leaves it without
    /// statistics (<see cref="ForgetStatisticsAsync"/>).
    /// </summary>
    public static async Task SeedAsync(
        MigratedDatabase db, Guid tenant, string table, string columns, string values, int rows, bool analysed = true)
    {
        if (!analysed)
            await ForgetStatisticsAsync(db, table);

        await using var conn = new NpgsqlConnection(db.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"plan-{tenant:N}", "plan-test");
        await conn.PinTenantAsync(tenant);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"INSERT INTO {table} {columns} SELECT {values} FROM generate_series(1, {rows}) g";
            cmd.Parameters.AddWithValue("tid", tenant);
            await cmd.ExecuteNonQueryAsync();
        }

        if (!analysed)
            return;

        await using var analyze = conn.CreateCommand();
        analyze.CommandText = $"ANALYZE {table}";
        await analyze.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Leaves <paramref name="tables"/> as a first import or a restore leaves them, which the planner has no
    /// statistics for: autovacuum off on them, and what an earlier <c>ANALYZE</c> of the database recorded
    /// dropped, since a test before this one may have analysed them.
    /// </summary>
    public static async Task ForgetStatisticsAsync(MigratedDatabase db, params string[] tables)
    {
        await using var conn = new NpgsqlConnection(db.SuperuserConnectionString);
        await conn.OpenAsync();
        foreach (var table in tables)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                ALTER TABLE {table} SET (autovacuum_enabled = false);
                DELETE FROM pg_statistic WHERE starelid = '{table}'::regclass;
                UPDATE pg_class SET reltuples = -1, relpages = 0, relallvisible = 0 WHERE oid = '{table}'::regclass;
                """;
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
