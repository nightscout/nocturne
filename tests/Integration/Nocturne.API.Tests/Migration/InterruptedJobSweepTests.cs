using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Integration.Migration;

/// <summary>
/// The restart sweep ends the resets an older version left live, and leaves every job the ledger resumes.
/// </summary>
[Trait("Category", "Integration")]
public class InterruptedJobSweepTests(InterruptedJobSweepPostgresFixture fixture)
    : IClassFixture<InterruptedJobSweepPostgresFixture>
{
    private static readonly Guid TenantId = InterruptedJobSweepPostgresFixture.TenantId;
    private static readonly Guid SourceId = InterruptedJobSweepPostgresFixture.SourceId;
    private readonly MigratedDatabase _database = fixture;

    /// <summary>A live migration run is resumed by its job, so the sweep leaves it live.</summary>
    [Fact]
    public async Task EveryMigrationState_IsLeftAlone()
    {
        var rows = Enum.GetNames<MigrationJobState>()
            .Select(name => (Id: Guid.CreateVersion7(), State: name))
            .ToList();
        await using (var conn = await OpenSuperuserAsync())
        {
            foreach (var (id, state) in rows)
            {
                await conn.ExecuteAsync($"""
                    INSERT INTO migration_runs (id, source_id, tenant_id, mode, created_at, started_at, state, entries_migrated, treatments_migrated, revision)
                    VALUES ('{id}', '{SourceId}', '{TenantId}', 'Api', now(), now(), '{state}', 0, 0, 0);
                    """);
            }
        }

        await Sweep();

        await using var read = await OpenSuperuserAsync();
        foreach (var (id, state) in rows)
        {
            var after = await read.ScalarAsync<string?>($"SELECT state FROM migration_runs WHERE id = '{id}'");
            after.Should().Be(state, $"a {state} run");
        }
    }

    [Fact]
    public async Task AnOlderVersionsLiveReset_IsMarkedInterrupted_AndEveryOtherStateIsLeftAlone()
    {
        var rows = new List<(Guid Id, string State)>();
        foreach (var state in Enum.GetNames<ConnectorResetJobState>())
            rows.Add((await InsertResetAsync(state, "NULL", "1 minute"), state));

        await Sweep();

        foreach (var (id, state) in rows)
        {
            var wasLive = Enum.Parse<ConnectorResetJobState>(state).IsLive();
            (await ResetStateAsync(id)).Should().Be(
                wasLive ? nameof(ConnectorResetJobState.Interrupted) : state, $"a {state} job");
        }
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Running")]
    public async Task ALiveResetWithARequest_IsLeftToTheJobLedgerAtAnyAge(string state)
    {
        var id = await InsertResetAsync(state, "'{}'", "30 days");

        await Sweep();

        (await ResetStateAsync(id)).Should().Be(state, "another process may be running it");
    }

    [Fact]
    public async Task ALiveReimport_IsLeftToTheJobLedger()
    {
        var id = await InsertResetAsync("Running", "NULL", "30 days", recorrection: "'{}'");

        await Sweep();

        (await ResetStateAsync(id)).Should().Be("Running", "its job resumes it");
    }

    [Fact]
    public async Task ASweepWithAnAgeLimit_LeavesAYoungerReset()
    {
        var young = await InsertResetAsync("Running", "NULL", "5 hours");
        var old = await InsertResetAsync("Running", "NULL", "7 hours");

        await Sweep(TimeSpan.FromHours(6));

        (await ResetStateAsync(young)).Should().Be("Running", "the older version may still run it");
        (await ResetStateAsync(old)).Should().Be("Interrupted");
    }

    private async Task<Guid> InsertResetAsync(string state, string request, string age, string recorrection = "NULL")
    {
        var id = Guid.CreateVersion7();
        await using var conn = await OpenSuperuserAsync();
        await conn.ExecuteAsync($"""
            INSERT INTO connector_reset_jobs (id, tenant_id, tenant_slug, state, created_at, total_connectors, completed_connectors, request_json, recorrection_json)
            VALUES ('{id}', '{TenantId}', 'sweep', '{state}', now() - interval '{age}', 0, 0, {request}, {recorrection});
            """);
        return id;
    }

    private async Task<string?> ResetStateAsync(Guid id)
    {
        await using var conn = await OpenSuperuserAsync();
        return await conn.ScalarAsync<string?>($"SELECT state FROM connector_reset_jobs WHERE id = '{id}'");
    }

    private Task Sweep(TimeSpan olderThan = default) =>
        DatabaseInitializationExtensions.MarkInterruptedResetJobsAsync(
            _database.MigratorConnectionString, olderThan, NullLogger.Instance);

    private Task<NpgsqlConnection> OpenSuperuserAsync() => OpenAsync(_database);

    internal static async Task<NpgsqlConnection> OpenAsync(MigratedDatabase database)
    {
        var conn = new NpgsqlConnection(database.SuperuserConnectionString);
        await conn.OpenAsync();
        return conn;
    }
}

public sealed class InterruptedJobSweepPostgresFixture() : MigratedDatabase("interrupted_sweep")
{
    internal static readonly Guid TenantId = Guid.Parse("44444444-4444-7444-8444-444444444444");
    internal static readonly Guid SourceId = Guid.Parse("55555555-5555-7555-8555-555555555555");

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await using var conn = await InterruptedJobSweepTests.OpenAsync(this);
        await conn.SeedTenantAsync(TenantId, "sweep", "Sweep");
        await conn.ExecuteAsync($"""
            INSERT INTO migration_sources (id, tenant_id, mode, source_identifier, created_at)
            VALUES ('{SourceId}', '{TenantId}', 'Api', 'https://source.example', now());
            """);
    }
}
