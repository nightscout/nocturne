using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using static Nocturne.Infrastructure.Data.Tests.ConnectorFoodEntryRaceData;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// <see cref="Nocturne.Infrastructure.Data.Repositories.ConnectorFoodEntryRepository.PurgeSourceAsync"/> and the
/// import after it against real Postgres under the runtime role and Row Level Security.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class ConnectorFoodEntryPurgeTests(RlsCompletenessFixture fx)
{
    private static ConnectorFoodEntryImport Import(string id) => new()
    {
        ConnectorSource = Connector,
        ExternalEntryId = id,
        ConsumedAt = DateTimeOffset.UtcNow,
        Carbs = 12,
        Servings = 1,
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Takes_the_entries_of_one_tenant_and_matches_one_that_comes_back_to_its_line(bool keepOut)
    {
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        var tenant = await SeedTenantAsync(fx, "purge");
        var other = await SeedTenantAsync(fx, "purge-other");
        var entries = await SeedEntriesAsync(provider, tenant, 2);
        var others = await SeedEntriesAsync(provider, other, 1);
        var meal = await SeedCarbIntakeAsync(provider, tenant);
        await using var scope = provider.CreateAsyncScope();
        var repository = Repository(scope.ServiceProvider, tenant);
        (await repository.AcceptMatchAsync(entries[0], Row(meal))).Should().Be(AcceptMatchOutcome.Linked);
        (await repository.DescribeSourceAsync(Connector, null, DateTime.UtcNow.AddHours(-24)))!.Count.Should().Be(2);

        var purge = await repository.PurgeSourceAsync(Connector, keepOut);

        purge.Count.Should().Be(2);
        purge.Pending.Should().Equal(entries[1]);
        (await repository.DescribeSourceAsync(Connector, null, DateTime.UtcNow.AddHours(-24))).Should().BeNull();
        (await StoredAsync(provider, tenant, entries[0])).Should().Be((ConnectorFoodEntryStatus.Deleted, (Guid?)meal));
        (await StoredAsync(provider, other, others[0])).Status.Should().Be(ConnectorFoodEntryStatus.Pending);
        (await RowsAsync(provider, tenant, meal)).Should().Be(1);

        var again = await repository.UpsertAsync([Import("entry-0"), Import("entry-1")]);

        again.Entries.Select(e => e.Status).Should().Equal(
            keepOut ? [] : [ConnectorFoodEntryStatus.Matched, ConnectorFoodEntryStatus.Pending]);
        (await RowsAsync(provider, tenant, meal)).Should().Be(1);
    }

    [Fact]
    public async Task An_accept_that_commits_while_the_purge_waits_for_it_keeps_its_match()
    {
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        var tenant = await SeedTenantAsync(fx, "purge-race");
        var entry = (await SeedEntriesAsync(provider, tenant, 1))[0];
        var meal = await SeedCarbIntakeAsync(provider, tenant);
        await using var scope = provider.CreateAsyncScope();
        await using var accept = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        var purge = Task.FromResult(new ConnectorFoodEntryPurge(0, []));

        await accept.ExecuteInTransactionAsync(async token =>
        {
            await accept.ConnectorFoodEntries.Where(e => e.Id == entry).ExecuteUpdateAsync(s => s
                .SetProperty(e => e.Status, ConnectorFoodEntryStatus.Matched)
                .SetProperty(e => e.MatchedCarbIntakeId, meal), token);
            purge = Task.Run(() => Repository(scope.ServiceProvider, tenant).PurgeSourceAsync(Connector, keepOut: false), token);
            await Task.WhenAny(purge, Task.Delay(TimeSpan.FromSeconds(1), token));
            purge.IsCompleted.Should().BeFalse("the accept holds the row");
        });
        await purge;

        (await StoredAsync(provider, tenant, entry)).Should().Be((ConnectorFoodEntryStatus.Deleted, (Guid?)meal));
    }
}
