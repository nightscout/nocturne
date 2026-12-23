using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A batch of food entries reads what is stored for it with a fixed number of queries per
/// <see cref="ConnectorFoodEntryRepository.LookupChunk"/>, and a read by a long id list is planned for its values.
/// </summary>
[Trait("Category", "Integration")]
public class ConnectorFoodEntryBatchReadTests(ConnectorFoodEntryBatchReadTests.Database database)
    : IClassFixture<ConnectorFoodEntryBatchReadTests.Database>
{
    private const string Source = "myfitnesspal-connector";
    private const string PlanSetting = "SET LOCAL plan_cache_mode = force_custom_plan";

    private readonly Statements _statements = new();

    public sealed class Database() : MigratedDatabase("connector_food_batch_read");

    private static ConnectorFoodEntryImport[] Imports(int count, decimal carbs = 10) =>
    [
        .. Enumerable.Range(0, count).Select(i => new ConnectorFoodEntryImport
        {
            ConnectorSource = Source,
            ExternalEntryId = $"entry-{i}",
            ConsumedAt = new DateTimeOffset(2026, 7, 20, 8, 0, 0, TimeSpan.Zero),
            Carbs = carbs,
            Food = new ConnectorFoodImport { ExternalId = $"food-{i}", Name = $"food {i}", Carbs = carbs },
        }),
    ];

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(
        database.AppConnectionString, tenant, interceptors: [_statements], npgsql: TestContexts.Retrying);

    private static ConnectorFoodEntryRepository Repository(NocturneDbContext context) =>
        new(context.AsFactory(), NullLogger<ConnectorFoodEntryRepository>.Instance, time: TimeProvider.System);

    private async Task<int> ReadsOfAsync(Guid tenant, ConnectorFoodEntryImport[] imports)
    {
        await using var context = Context(tenant);
        _statements.Sent.Clear();
        await Repository(context).UpsertAsync(imports);
        return _statements.Sent.Count(sql => sql.StartsWith("SELECT", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_reads_of_a_batch_do_not_grow_with_its_imports(bool alreadyStored)
    {
        var tenant = await SeedTenantAsync();
        if (alreadyStored)
            await ReadsOfAsync(tenant, Imports(300));

        var few = await ReadsOfAsync(tenant, Imports(10, carbs: 20));
        var many = await ReadsOfAsync(tenant, Imports(300, carbs: 30));

        few.Should().Be(4, "the entries, the foods and the blocks of each are read once");
        many.Should().Be(few);
    }

    [Fact]
    public async Task A_batch_longer_than_a_chunk_reads_once_more_and_updates_every_stored_row()
    {
        var tenant = await SeedTenantAsync();
        var count = ConnectorFoodEntryRepository.LookupChunk + 1;
        await ReadsOfAsync(tenant, Imports(count));

        (await ReadsOfAsync(tenant, Imports(count, carbs: 25))).Should().Be(8);

        await using var context = Context(tenant);
        (await context.ConnectorFoodEntries.AsNoTracking().ToListAsync())
            .Should().HaveCount(count).And.OnlyContain(e => e.Carbs == 25 && e.FoodId != null);
        (await context.Foods.AsNoTracking().ToListAsync())
            .Should().HaveCount(count).And.OnlyContain(f => f.Carbs == 25);
    }

    [Fact]
    public async Task A_long_id_list_is_read_with_a_plan_for_its_values()
    {
        var tenant = await SeedTenantAsync();
        await using var context = Context(tenant);
        var repository = Repository(context);
        _statements.Sent.Clear();
        var upsert = await repository.UpsertAsync(Imports(20));
        _statements.Sent.Should().ContainSingle(sql => sql == PlanSetting);
        _statements.Sent.First().Should().Be(PlanSetting);

        await ShouldPlanAsync(() => repository.GetBySourceExternalIdsAsync(
            Source, [.. upsert.Entries.Select(e => e.ExternalEntryId)]));
        await ShouldPlanAsync(() => repository.GetByIdsAsync(upsert.Entries.Select(e => e.Id)));
        await ShouldPlanAsync(() => repository.SetResolutionAsync(
            [.. upsert.Entries.Select(e => e.Id)], ConnectorFoodEntryStatus.Standalone, null));

        async Task ShouldPlanAsync(Func<Task> read)
        {
            _statements.Sent.Clear();
            await read();
            _statements.Sent.First().Should().Be(PlanSetting);
        }
    }

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"food-read-{tenant:N}", "connector-food-batch-read-test");
        return tenant;
    }

    private sealed class Statements : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Sent { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Sent.Enqueue(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Sent.Enqueue(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
