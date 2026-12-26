using Npgsql;
using Xunit;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// An xUnit class fixture holding one fully migrated database cloned from <see cref="SharedPostgres"/>.
/// A test class names it once: <c>public sealed class Database() : MigratedDatabase("team_staff");</c>.
/// A fixture that seeds data derives and extends <see cref="InitializeAsync"/>.
/// <para>
/// A test class that seeds rows in bulk derives from it instead, so that each of its tests has a database of
/// its own, which is dropped when the test ends: rows left in a shared database fill the disk and change the
/// statistics that the next test plans with.
/// </para>
/// </summary>
/// <param name="prefix">Prefix of the database name. <see cref="SharedPostgres"/> appends a per-process sequence number, so two fixtures with one prefix still get separate databases.</param>
public class MigratedDatabase(string prefix) : IAsyncLifetime
{
    private TestDatabase _created = null!;

    public string Name => _created.Name;

    public string AppConnectionString => _created.AppConnectionString;

    public string MigratorConnectionString => _created.MigratorConnectionString;

    public string SuperuserConnectionString => _created.SuperuserConnectionString;

    public virtual async Task InitializeAsync() => _created = await SharedPostgres.CreateMigratedDatabaseAsync(prefix);

    public Task<NpgsqlConnection> OpenAppConnectionAsync() => OpenAsync(AppConnectionString);

    public Task<NpgsqlConnection> OpenMigratorConnectionAsync() => OpenAsync(MigratorConnectionString);

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        return conn;
    }

    /// <remarks>
    /// The databases of a run share one data directory in memory, and those of all its classes together do not fit.
    /// </remarks>
    public virtual async Task DisposeAsync()
    {
        if (_created is null)
            return;

        var maintenance = new NpgsqlConnectionStringBuilder(SuperuserConnectionString) { Database = "postgres", Pooling = false };
        await using var conn = new NpgsqlConnection(maintenance.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync($"""DROP DATABASE IF EXISTS "{Name}" WITH (FORCE)""");
    }
}
