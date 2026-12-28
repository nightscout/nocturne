using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Database;
using Npgsql;

namespace Nocturne.API.Tests.Services.Database;

/// <summary>
/// The <c>migrate</c> verb's own checks, which run before it touches a database, and the exit code it
/// gives for what the step did. The step itself is covered by the migration integration tests and, as a
/// command on the image, by the e2e upgrade.
/// </summary>
[Trait("Category", "Unit")]
public class MigrateCommandTests
{
    private const string App = "Host=localhost;Database=nocturne;Username=nocturne_app;Password=a";
    private const string Migrator = "Host=localhost;Database=nocturne;Username=nocturne_migrator;Password=m";

    private static readonly IServiceProvider Services =
        new ServiceCollection().AddLogging().BuildServiceProvider();

    [Fact]
    public void Only_the_verb_as_the_first_argument_invokes_the_command()
    {
        MigrateCommand.IsInvoked(["migrate"]).Should().BeTrue();
        MigrateCommand.IsInvoked([]).Should().BeFalse();
        MigrateCommand.IsInvoked(["--urls", "migrate"]).Should().BeFalse();
        MigrateCommand.IsInvoked(["Migrate"]).Should().BeFalse();
    }

    [Theory]
    [InlineData("--force")]
    [InlineData("--require-overlap-safe", "--force")]
    [InlineData("--require-overlap-safe", "--require-overlap-safe")]
    public async Task Refuses_an_argument_it_does_not_take(params string[] options)
    {
        var code = await MigrateCommand.RunAsync(Services, App, Migrator, ["migrate", .. options], CancellationToken.None);

        code.Should().Be(MigrateCommand.Failed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Fails_without_the_migrator_connection_string(string? migrator)
    {
        var code = await MigrateCommand.RunAsync(Services, App, migrator, ["migrate"], CancellationToken.None);

        code.Should().Be(MigrateCommand.Failed);
    }

    [Fact]
    public async Task Fails_when_the_migrator_and_the_app_are_one_role()
    {
        var code = await MigrateCommand.RunAsync(Services, App, App, ["migrate"], CancellationToken.None);

        code.Should().Be(MigrateCommand.Failed);
    }

    private static DatabaseSteps Steps(Func<IReadOnlyList<string>> passes) => new(
        Migrate: (_, _) => Task.FromResult<IReadOnlyList<string>>([]),
        Verify: _ => Task.FromResult<IReadOnlyList<string>>([]),
        Reconcile: _ => Task.FromResult<IReadOnlyList<string>>([]),
        MarkInterruptedJobs: (_, _) => Task.CompletedTask,
        ProtectKeyRing: _ => Task.CompletedTask,
        ValidateConfiguration: _ => Task.CompletedTask,
        SyncConfigProviders: _ => Task.CompletedTask,
        CheckProviderSecrets: _ => Task.CompletedTask,
        RunDataPasses: _ => Task.FromResult(passes()));

    [Fact]
    public async Task Succeeds_when_every_step_finished()
    {
        var code = await MigrateCommand.ExecuteAsync(Steps(() => []), NullLogger.Instance, CancellationToken.None);

        code.Should().Be(MigrateCommand.Succeeded);
    }

    [Fact]
    public async Task Fails_when_a_pass_did_not_finish_for_a_tenant()
    {
        var code = await MigrateCommand.ExecuteAsync(
            Steps(() => ["the alert condition rewrite, which failed for 1 tenant(s)"]), NullLogger.Instance, CancellationToken.None);

        code.Should().Be(MigrateCommand.Failed);
    }

    public static TheoryData<Exception> StepFailures => new()
    {
        new InvalidOperationException("refused"),
        new NpgsqlException("unreachable"),
        new TimeoutException("timed out"),
    };

    [Theory]
    [MemberData(nameof(StepFailures))]
    public async Task Fails_with_exit_code_1_when_a_step_throws(Exception failure)
    {
        var code = await MigrateCommand.ExecuteAsync(Steps(() => throw failure), NullLogger.Instance, CancellationToken.None);

        code.Should().Be(MigrateCommand.Failed);
    }
}
