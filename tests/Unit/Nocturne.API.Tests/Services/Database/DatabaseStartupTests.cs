using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Database;
using Nocturne.API.Services.Migration;
using Nocturne.Infrastructure.Data.Configuration;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Database;

/// <summary>
/// The order and the outcome of the database work before the API serves, and of the <c>migrate</c>
/// step, over steps that record their calls.
/// </summary>
[Trait("Category", "Unit")]
public class DatabaseStartupTests
{
    private static readonly IReadOnlyList<string> None = [];

    private sealed class Recorder
    {
        public List<string> Calls { get; } = [];
        public IReadOnlyList<string> Ahead { get; init; } = None;
        public IReadOnlyList<string> UnfinishedReconcile { get; init; } = None;
        public IReadOnlyList<string> UnfinishedPasses { get; init; } = None;

        public DatabaseSteps Steps => new(
            Migrate: (asOperatorStep, _) =>
            {
                Calls.Add(asOperatorStep ? "migrate-step" : "migrate");
                return Task.FromResult(Ahead);
            },
            Verify: _ =>
            {
                Calls.Add("verify");
                return Task.FromResult(Ahead);
            },
            Reconcile: _ =>
            {
                Calls.Add("reconcile");
                return Task.FromResult(UnfinishedReconcile);
            },
            MarkInterruptedJobs: (mode, _) =>
            {
                Calls.Add($"mark-interrupted-{mode}");
                return Task.CompletedTask;
            },
            ProtectKeyRing: _ =>
            {
                Calls.Add("key-ring");
                return Task.CompletedTask;
            },
            ValidateConfiguration: _ =>
            {
                Calls.Add("validate");
                return Task.CompletedTask;
            },
            SyncConfigProviders: _ =>
            {
                Calls.Add("oidc");
                return Task.CompletedTask;
            },
            CheckProviderSecrets: _ =>
            {
                Calls.Add("oidc-secrets");
                return Task.CompletedTask;
            },
            RunDataPasses: _ =>
            {
                Calls.Add("passes");
                return Task.FromResult(UnfinishedPasses);
            });
    }

    private static Task StartAsync(Recorder recorder, StartupMigrations mode) =>
        DatabaseStartup.StartAsync(recorder.Steps, mode, NullLogger.Instance, CancellationToken.None);

    [Fact]
    public async Task An_Apply_start_keeps_the_order_it_had_before_the_migrate_step()
    {
        var recorder = new Recorder();

        await StartAsync(recorder, StartupMigrations.Apply);

        recorder.Calls.Should().Equal("migrate", "reconcile", "mark-interrupted-Apply", "key-ring", "validate", "oidc", "oidc-secrets", "passes");
    }

    [Fact]
    public async Task An_Apply_start_serves_when_a_pass_did_not_finish()
    {
        var recorder = new Recorder { UnfinishedPasses = ["the alert condition rewrite"] };

        var start = () => StartAsync(recorder, StartupMigrations.Apply);

        await start.Should().NotThrowAsync("an Apply start always logged a failed pass and went on");
    }

    [Fact]
    public async Task A_Verify_start_runs_every_idempotent_step_but_the_migrations_and_marks_orphans_as_Verify_does()
    {
        var recorder = new Recorder();

        await StartAsync(recorder, StartupMigrations.Verify);

        recorder.Calls.Should().Equal("verify", "reconcile", "mark-interrupted-Verify", "key-ring", "validate", "oidc", "oidc-secrets", "passes");
    }

    [Fact]
    public async Task A_Verify_start_refuses_to_serve_when_a_data_pass_did_not_finish()
    {
        var recorder = new Recorder { UnfinishedPasses = ["the alert condition rewrite, which failed for 1 tenant(s)"] };

        var start = () => StartAsync(recorder, StartupMigrations.Verify);

        (await start.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("the alert condition rewrite, which failed for 1 tenant(s)")
            .And.Contain("fix their rows, or start this instance with PostgreSql:StartupMigrations=Apply");
    }

    private static readonly Guid FailedTenant = new(7, 0, 0, new byte[8]);

    private static ConditionSchemaMigration.Summary Conditions(params Guid[] failed) =>
        new(3, 10, 4, 0, 0, 0, failed);

    private static MemberUsernameBackfill.Summary Usernames(params Guid[] failed) =>
        new(3, 5, 0, failed);

    private static MigrationSourceHashRewrite.Summary Sources(params Guid[] failed) =>
        new(3, 2, failed);

    [Fact]
    public void Data_passes_that_failed_for_no_tenant_leave_nothing_unfinished()
    {
        DatabaseStartup.UnfinishedDataPasses(Conditions(), Usernames(), Sources()).Should().BeEmpty();
    }

    [Fact]
    public void A_condition_rewrite_that_failed_for_a_tenant_is_unfinished_work_naming_it()
    {
        DatabaseStartup.UnfinishedDataPasses(Conditions(FailedTenant), Usernames(), Sources()).Should().ContainSingle()
            .Which.Should().Contain("alert condition rewrite").And.Contain("1 tenant(s)").And.Contain(FailedTenant.ToString());
    }

    [Fact]
    public void A_member_username_copy_that_failed_for_a_tenant_is_unfinished_work_naming_it()
    {
        DatabaseStartup.UnfinishedDataPasses(Conditions(), Usernames(FailedTenant), Sources()).Should().ContainSingle()
            .Which.Should().Contain("member username copy").And.Contain("1 tenant(s)").And.Contain(FailedTenant.ToString());
    }

    [Fact]
    public void A_migration_source_rewrite_that_failed_for_a_tenant_is_unfinished_work_naming_it()
    {
        DatabaseStartup.UnfinishedDataPasses(Conditions(), Usernames(), Sources(FailedTenant)).Should().ContainSingle()
            .Which.Should().Contain("migration source digests").And.Contain("1 tenant(s)").And.Contain(FailedTenant.ToString());
    }

    [Fact]
    public void Every_pass_failing_is_unfinished_work()
    {
        DatabaseStartup.UnfinishedDataPasses(Conditions(FailedTenant), Usernames(FailedTenant), Sources(FailedTenant)).Should().HaveCount(3);
    }

    [Fact]
    public void A_refusal_names_failing_tenants_by_id_and_caps_the_list()
    {
        var tenants = Enumerable.Range(1, 12).Select(i => new Guid(i, 0, 0, new byte[8])).ToList();

        DatabaseStartup.TenantIds(tenants[..2]).Should().Be($"{tenants[0]}, {tenants[1]}");
        DatabaseStartup.TenantIds(tenants).Should().StartWith($"{tenants[0]}, ").And.EndWith($"{tenants[9]} and 2 more");
    }

    [Fact]
    public async Task A_start_on_a_database_a_newer_build_migrated_says_what_to_do()
    {
        var logger = new ListLogger();
        var recorder = new Recorder { Ahead = ["29990101000000_Later"] };

        await DatabaseStartup.StartAsync(recorder.Steps, StartupMigrations.Apply, logger, CancellationToken.None);

        logger.Warnings.Should().ContainSingle(w =>
            w.Contains("29990101000000_Later") && w.Contains("If you went back to this build on purpose") &&
            w.Contains("start the newer build's image"));
    }

    [Fact]
    public async Task A_Verify_start_serves_when_only_a_reconciler_did_not_finish()
    {
        var recorder = new Recorder { UnfinishedReconcile = ["the storage parameters of 1 table(s)"] };

        var start = () => StartAsync(recorder, StartupMigrations.Verify);

        await start.Should().NotThrowAsync("storage parameters and membership reasons do not change what the build can read");
    }

    [Theory]
    [InlineData(StartupMigrations.Apply, "migrate")]
    [InlineData(StartupMigrations.Verify, "verify")]
    public async Task A_start_on_a_database_a_newer_build_migrated_leaves_the_derived_state_and_the_rows_to_that_build(
        StartupMigrations mode, string first)
    {
        var recorder = new Recorder { Ahead = ["29990101000000_Later"] };

        await StartAsync(recorder, mode);

        recorder.Calls.Should().StartWith(first)
            .And.NotContain("reconcile")
            .And.NotContain("passes")
            .And.ContainInConsecutiveOrder("key-ring", "validate");
    }

    [Fact]
    public async Task The_migrate_step_checks_the_configuration_before_it_rewrites_rows()
    {
        var recorder = new Recorder();

        var unfinished = await DatabaseStartup.ApplyAsync(recorder.Steps, NullLogger.Instance, CancellationToken.None);

        recorder.Calls.Should().Equal("migrate-step", "reconcile", "key-ring", "validate", "passes");
        unfinished.Should().BeEmpty();
    }

    [Fact]
    public async Task The_migrate_step_reports_every_reconciler_and_pass_that_did_not_finish()
    {
        var recorder = new Recorder
        {
            UnfinishedReconcile = ["the membership reasons check"],
            UnfinishedPasses = ["the alert condition rewrite, which failed for 2 tenant(s)"],
        };

        var unfinished = await DatabaseStartup.ApplyAsync(recorder.Steps, NullLogger.Instance, CancellationToken.None);

        unfinished.Should().Equal("the membership reasons check", "the alert condition rewrite, which failed for 2 tenant(s)");
    }
}
