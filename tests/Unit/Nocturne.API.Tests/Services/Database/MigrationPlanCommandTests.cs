using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Database;
using Nocturne.Infrastructure.Data;
using Npgsql;

namespace Nocturne.API.Tests.Services.Database;

/// <summary>
/// The <c>migration-plan</c> verb's own checks and the JSON it prints, which an operator's update
/// script reads. Reading the plan from a database is covered by the migration integration tests.
/// </summary>
[Trait("Category", "Unit")]
public class MigrationPlanCommandTests
{
    private static readonly IServiceProvider Services =
        new ServiceCollection().AddLogging().BuildServiceProvider();

    [Fact]
    public void Only_the_verb_as_the_first_argument_invokes_the_command()
    {
        MigrationPlanCommand.IsInvoked(["migration-plan"]).Should().BeTrue();
        MigrationPlanCommand.IsInvoked(["migrate"]).Should().BeFalse();
        MigrationPlanCommand.IsInvoked(["--urls", "migration-plan"]).Should().BeFalse();
    }

    [Fact]
    public async Task Prints_whether_the_plan_is_overlap_safe_and_each_pending_migration()
    {
        var plan = new MigrationPlan("1_A",
        [
            new PendingMigration("2_B", MigrationOverlap.Safe, null),
            new PendingMigration("3_C", MigrationOverlap.Unsafe, "Drops a column."),
            new PendingMigration("4_D", MigrationOverlap.Undeclared, null),
        ], [], []);
        var output = new StringWriter();

        await MigrationPlanCommand.Write(plan, output);

        using var json = JsonDocument.Parse(output.ToString());
        var root = json.RootElement;
        root.GetProperty("overlapSafe").GetBoolean().Should().BeFalse();
        root.GetProperty("lastApplied").GetString().Should().Be("1_A");
        root.GetProperty("pending").EnumerateArray()
            .Select(p => (p.GetProperty("id").GetString(), p.GetProperty("overlap").GetString(),
                p.GetProperty("reason").ValueKind == JsonValueKind.Null ? null : p.GetProperty("reason").GetString()))
            .Should().Equal(("2_B", "safe", null), ("3_C", "unsafe", "Drops a column."), ("4_D", "undeclared", null));
    }

    [Fact]
    public async Task Prints_an_empty_plan_as_overlap_safe()
    {
        var output = new StringWriter();

        await MigrationPlanCommand.Write(new MigrationPlan("1_A", [], [], []), output);

        using var json = JsonDocument.Parse(output.ToString());
        json.RootElement.GetProperty("overlapSafe").GetBoolean().Should().BeTrue();
        json.RootElement.GetProperty("pending").GetArrayLength().Should().Be(0);
        json.RootElement.GetProperty("unknownApplied").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Prints_the_migrations_a_newer_build_applied_and_exits_not_overlap_safe()
    {
        var plan = new MigrationPlan("9_Z", [], ["9_Z"], []);
        var output = new StringWriter();

        await MigrationPlanCommand.Write(plan, output);

        using var json = JsonDocument.Parse(output.ToString());
        json.RootElement.GetProperty("overlapSafe").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("unknownApplied").EnumerateArray().Select(e => e.GetString()).Should().Equal("9_Z");
        MigrationPlanCommand.ExitCodeFor(plan).Should().Be(MigrationPlanCommand.NotOverlapSafe);
    }

    [Fact]
    public async Task Prints_a_migration_that_left_the_code_without_changing_the_answer()
    {
        var plan = new MigrationPlan("9_Z", [], [], ["5_Folded"]);
        var output = new StringWriter();

        await MigrationPlanCommand.Write(plan, output);

        using var json = JsonDocument.Parse(output.ToString());
        json.RootElement.GetProperty("overlapSafe").GetBoolean().Should().BeTrue();
        json.RootElement.GetProperty("removedApplied").EnumerateArray().Select(e => e.GetString()).Should().Equal("5_Folded");
        MigrationPlanCommand.ExitCodeFor(plan).Should().Be(MigrationPlanCommand.OverlapSafe);
    }

    public static TheoryData<Exception> ReadFailures => new()
    {
        new InvalidOperationException("predates the baseline"),
        new NpgsqlException("unreachable"),
        new PostgresException("permission denied for table __EFMigrationsHistory", "ERROR", "ERROR", "42501"),
        new TimeoutException("timed out"),
    };

    [Theory]
    [MemberData(nameof(ReadFailures))]
    public async Task Exits_1_and_prints_nothing_when_the_plan_cannot_be_read(Exception failure)
    {
        var output = new StringWriter();

        var code = await MigrationPlanCommand.ExecuteAsync(() => throw failure, NullLogger.Instance, output);

        code.Should().Be(MigrationPlanCommand.Failed);
        output.ToString().Should().BeEmpty();
    }

    [Fact]
    public async Task Refuses_an_argument_it_does_not_take_and_prints_nothing()
    {
        var output = new StringWriter();

        var code = await MigrationPlanCommand.RunAsync(
            Services, "Host=localhost;Username=nocturne_migrator", ["migration-plan", "--json"], output, CancellationToken.None);

        code.Should().Be(MigrationPlanCommand.Failed);
        output.ToString().Should().BeEmpty();
    }

    [Fact]
    public async Task Fails_without_the_migrator_connection_string_and_prints_nothing()
    {
        var output = new StringWriter();

        var code = await MigrationPlanCommand.RunAsync(Services, null, ["migration-plan"], output, CancellationToken.None);

        code.Should().Be(MigrationPlanCommand.Failed);
        output.ToString().Should().BeEmpty();
    }
}
