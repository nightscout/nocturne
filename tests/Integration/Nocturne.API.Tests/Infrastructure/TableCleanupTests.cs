using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Infrastructure;

[Collection(ApiIntegrationShards.Nine)]
[Trait("Category", "Integration")]
public class TableCleanupTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly string[] Listed = ["cleanup_probe", "cleanup_probe_idle"];

    /// <summary>Long enough for the cleanup to have met the transaction in flight.</summary>
    private static readonly TimeSpan WhileItWaits = TimeSpan.FromMilliseconds(300);

    private NpgsqlConnection _conn = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _conn = await OpenPostgresAsync();
        await _conn.ExecuteAsync(
            """
            CREATE TABLE cleanup_probe (id int PRIMARY KEY);
            CREATE TABLE cleanup_probe_idle (id int PRIMARY KEY);
            CREATE TABLE cleanup_probe_child (id int PRIMARY KEY, probe_id int REFERENCES cleanup_probe);
            CREATE TABLE cleanup_probe_grandchild (child_id int REFERENCES cleanup_probe_child);
            CREATE TABLE cleanup_probe_other (id int);
            """);
    }

    public override async Task DisposeAsync()
    {
        await _conn.ExecuteAsync(
            "DROP TABLE cleanup_probe_grandchild, cleanup_probe_child, cleanup_probe_idle, cleanup_probe, cleanup_probe_other");
        await _conn.DisposeAsync();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task Empties_the_tables_and_each_that_refers_to_them_and_no_other()
    {
        await _conn.ExecuteAsync(
            """
            INSERT INTO cleanup_probe VALUES (1);
            INSERT INTO cleanup_probe_child VALUES (1, 1);
            INSERT INTO cleanup_probe_grandchild VALUES (1);
            INSERT INTO cleanup_probe_other VALUES (1);
            """);

        await TableCleanup.EmptyAsync(_conn, Listed);

        (await CountAsync("cleanup_probe")).Should().Be(0);
        (await CountAsync("cleanup_probe_child")).Should().Be(0);
        (await CountAsync("cleanup_probe_grandchild")).Should().Be(0);
        (await CountAsync("cleanup_probe_other")).Should().Be(1);
    }

    [Fact]
    public async Task Empties_a_referring_table_whose_rows_name_no_row_of_an_empty_one()
    {
        await _conn.ExecuteAsync("INSERT INTO cleanup_probe_grandchild VALUES (NULL)");

        await TableCleanup.EmptyAsync(_conn, Listed);

        (await CountAsync("cleanup_probe_grandchild")).Should().Be(0);
    }

    [Fact]
    public async Task Leaves_the_file_of_an_empty_table()
    {
        await _conn.ExecuteAsync("INSERT INTO cleanup_probe VALUES (1)");
        var (filled, idle) = (await FileAsync("cleanup_probe"), await FileAsync("cleanup_probe_idle"));

        await TableCleanup.EmptyAsync(_conn, Listed);

        (await FileAsync("cleanup_probe")).Should().NotBe(filled);
        (await FileAsync("cleanup_probe_idle")).Should().Be(idle);
    }

    [Fact]
    public async Task Waits_for_a_write_in_flight_and_empties_what_it_wrote()
    {
        await using var writer = await OpenPostgresAsync();
        await using var write = await writer.BeginTransactionAsync();
        await writer.ExecuteAsync("INSERT INTO cleanup_probe_idle VALUES (1)");

        var cleanup = TableCleanup.EmptyAsync(_conn, Listed);
        (await Task.WhenAny(cleanup, Task.Delay(WhileItWaits))).Should().NotBeSameAs(cleanup);
        await write.CommitAsync();
        await cleanup;

        (await CountAsync("cleanup_probe_idle")).Should().Be(0);
    }

    [Fact]
    public async Task Lets_a_transaction_in_flight_go_on_to_a_table_that_comes_before_the_one_it_holds()
    {
        await using var reader = await OpenPostgresAsync();
        await using var read = await reader.BeginTransactionAsync();
        await reader.ScalarAsync<long>("SELECT count(*) FROM cleanup_probe_idle");

        var cleanup = TableCleanup.EmptyAsync(_conn, Listed);
        (await Task.WhenAny(cleanup, Task.Delay(WhileItWaits))).Should().NotBeSameAs(cleanup);
        await reader.ScalarAsync<long>("SELECT count(*) FROM cleanup_probe");
        await read.CommitAsync();

        await cleanup;
    }

    [Fact]
    public async Task Names_a_table_the_schema_does_not_have()
    {
        var emptying = () => TableCleanup.EmptyAsync(_conn, ["cleanup_probe", "cleanup_probe_gone"]);

        (await emptying.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*no longer has: cleanup_probe_gone");
    }

    private Task<long> CountAsync(string table) => _conn.ScalarAsync<long>($"SELECT count(*) FROM {table}");

    private Task<uint> FileAsync(string table) => _conn.ScalarAsync<uint>($"SELECT pg_relation_filenode('{table}')");
}
