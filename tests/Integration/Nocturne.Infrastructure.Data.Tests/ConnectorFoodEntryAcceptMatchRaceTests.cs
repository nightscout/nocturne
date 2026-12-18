using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using static Nocturne.Infrastructure.Data.Tests.ConnectorFoodEntryRaceData;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// <see cref="ConnectorFoodEntryRepository.AcceptMatchAsync"/> against real Postgres under the runtime
/// role and Row Level Security: each accept runs in a scope of its own, as two requests would.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class ConnectorFoodEntryAcceptMatchRaceTests
{
    private const int Entries = 12;

    private readonly RlsCompletenessFixture _fx;

    public ConnectorFoodEntryAcceptMatchRaceTests(RlsCompletenessFixture fx) => _fx = fx;

    [Fact]
    public async Task Two_accepts_racing_for_one_entry_and_one_carb_intake_write_one_row()
    {
        await using var provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        var tenant = await SeedTenantAsync(_fx, "accept-match-race");
        var carbIntake = await SeedCarbIntakeAsync(provider, tenant);
        var entries = await SeedEntriesAsync(provider, tenant, Entries);

        foreach (var entry in entries)
        {
            var outcomes = await RaceAsync(provider, tenant, entry, carbIntake, carbIntake);

            outcomes.Should().BeEquivalentTo([AcceptMatchOutcome.Linked, AcceptMatchOutcome.AlreadyLinked]);
        }

        (await RowsAsync(provider, tenant, carbIntake)).Should().Be(Entries, "one row per entry, not one per accept");
    }

    [Fact]
    public async Task Two_accepts_racing_for_one_entry_and_two_carb_intakes_link_it_once_and_refuse_the_other()
    {
        await using var provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        var tenant = await SeedTenantAsync(_fx, "accept-match-race");
        var first = await SeedCarbIntakeAsync(provider, tenant);
        var second = await SeedCarbIntakeAsync(provider, tenant);
        var entries = await SeedEntriesAsync(provider, tenant, Entries);

        foreach (var entry in entries)
        {
            var outcomes = await RaceAsync(provider, tenant, entry, first, second);

            outcomes.Should().BeEquivalentTo([AcceptMatchOutcome.Linked, AcceptMatchOutcome.AlreadyResolved]);
        }

        (await RowsAsync(provider, tenant, first) + await RowsAsync(provider, tenant, second))
            .Should().Be(Entries, "each entry is on exactly one carb intake");
    }

    [Fact]
    public async Task An_accept_whose_commit_reports_failure_is_linked_once_when_the_commit_was_rolled_back()
    {
        await using var provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        var tenant = await SeedTenantAsync(_fx, "accept-match-lost-commit");
        var carbIntake = await SeedCarbIntakeAsync(provider, tenant);
        var entry = (await SeedEntriesAsync(provider, tenant, 1)).Single();
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);
        await using var connection = await OpenPinnedAsync(tenant);
        await using var retrying = Retrying(connection, tenant, fault);

        (await RepositoryOver(retrying).AcceptMatchAsync(entry, Row(carbIntake))).Should().Be(AcceptMatchOutcome.Linked);

        fault.Fired.Should().BeTrue();
        (await StoredAsync(provider, tenant, entry)).Status.Should().Be(ConnectorFoodEntryStatus.Matched);
        (await RowsAsync(provider, tenant, carbIntake)).Should().Be(1);
    }

    [Fact]
    public async Task An_accept_whose_commit_landed_but_reported_failure_is_linked_once_even_when_its_row_was_removed_after()
    {
        await using var provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        var tenant = await SeedTenantAsync(_fx, "accept-match-lost-commit");
        var carbIntake = await SeedCarbIntakeAsync(provider, tenant);
        var entry = (await SeedEntriesAsync(provider, tenant, 1)).Single();
        var row = Row(carbIntake);
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, async () =>
        {
            await using var writer = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
            await writer.TreatmentFoods.Where(t => t.Id == row.Id).ExecuteDeleteAsync();
        });
        await using var connection = await OpenPinnedAsync(tenant);
        await using var retrying = Retrying(connection, tenant, fault);

        (await RepositoryOver(retrying).AcceptMatchAsync(entry, row)).Should().Be(AcceptMatchOutcome.Linked);

        fault.Fired.Should().BeTrue();
        (await StoredAsync(provider, tenant, entry)).Status.Should().Be(ConnectorFoodEntryStatus.Matched);
    }

    private async Task<NpgsqlConnection> OpenPinnedAsync(Guid tenant)
    {
        var connection = new NpgsqlConnection(_fx.MigratorConnectionString);
        await connection.OpenAsync();
        await connection.PinTenantAsync(tenant);
        return connection;
    }

    private static NocturneDbContext Retrying(NpgsqlConnection connection, Guid tenant, FirstTransactionFault fault)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(connection, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .AddInterceptors(fault)
            .Options;
        return new NocturneDbContext(options) { TenantId = tenant };
    }

    private static ConnectorFoodEntryRepository RepositoryOver(NocturneDbContext context) =>
        new(new TestNocturneDbContextFactory(context), NullLogger<ConnectorFoodEntryRepository>.Instance, time: TimeProvider.System);

    private static async Task<AcceptMatchOutcome[]> RaceAsync(
        ServiceProvider provider, Guid tenant, Guid entry, Guid carbIntakeA, Guid carbIntakeB)
    {
        await using var scopeA = provider.CreateAsyncScope();
        await using var scopeB = provider.CreateAsyncScope();
        var a = Repository(scopeA.ServiceProvider, tenant);
        var b = Repository(scopeB.ServiceProvider, tenant);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<AcceptMatchOutcome> Accept(ConnectorFoodEntryRepository repository, Guid carbIntake)
        {
            await start.Task;
            return await repository.AcceptMatchAsync(entry, Row(carbIntake));
        }

        var racing = new[] { Task.Run(() => Accept(a, carbIntakeA)), Task.Run(() => Accept(b, carbIntakeB)) };
        start.SetResult();
        return await Task.WhenAll(racing).WaitAsync(Eventually.DefaultPatience);
    }
}
