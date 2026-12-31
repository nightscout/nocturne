using System.Data.Common;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// Every insert site outside an <see cref="ArrayInsertScope"/> saves through the change tracker, so a human writer's
/// inserts are stored and audited. Inside one, rows are inserted by arrays: a human writer is refused, and a system writer's rows
/// are stored as a save stores them.
/// </summary>
[Trait("Category", "Integration")]
public class ArrayInsertTests(ArrayInsertTests.Database database) : IClassFixture<ArrayInsertTests.Database>
{
    public sealed class Database() : MigratedDatabase("array_insert");

    private static readonly IAuditContext Human = new TestAuditActor { AuthType = "ApiKey" };

    private static readonly HashSet<string> Minted = new(StringComparer.Ordinal)
    {
        "id", "sys_created_at", "sys_updated_at", "created_at", "updated_at",
    };

    [Fact]
    public async Task Outside_the_scope_a_human_writers_bulk_insert_is_saved_and_audited()
    {
        var tenant = await SeedTenantAsync();
        await using var provider = Provider(Human);
        var spans = Spans("outside");

        await InsertAsync(provider, tenant, spans);

        await using var check = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        var ids = spans.Select(s => s.Id).ToList();
        (await check.StateSpans.AsNoTracking().CountAsync(s => ids.Contains(s.Id))).Should().Be(spans.Count);
        (await check.MutationAuditLog.AsNoTracking().CountAsync(a => a.Action == "create" && a.EntityId != null && ids.Contains(a.EntityId.Value)))
            .Should().Be(spans.Count);
    }

    [Fact]
    public async Task Outside_the_scope_a_human_writers_health_series_are_saved()
    {
        var tenant = await SeedTenantAsync();
        await using var provider = Provider(Human);
        await using var scope = provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, tenant);
        var repository = new HeartRateRepository(
            scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(), TimeProvider.System);

        await repository.UpsertAsync(
        [
            new HeartRate { Timestamp = DateTime.UtcNow.AddMinutes(-5), Bpm = 70, DataSource = "outside", SyncIdentifier = "beat" },
        ]);

        await using var check = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        (await check.HeartRates.AsNoTracking().CountAsync(h => h.SyncIdentifier == "beat")).Should().Be(1);
    }

    [Fact]
    public async Task Outside_the_scope_a_human_writers_duplicate_links_are_saved()
    {
        var tenant = await SeedTenantAsync();
        await using var provider = Provider(Human);
        var spans = Spans("linked");
        await InsertAsync(provider, tenant, spans);
        await using var scope = provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, tenant);
        var linker = new DuplicateLinker(
            scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(), NullLogger<DuplicateLinker>.Instance);

        await linker.DeduplicateBatchAsync(RecordType.StateSpan, LinkedRecordTypes.InputsOf(RecordType.StateSpan, spans));

        await using var check = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        var ids = spans.Select(s => s.Id).ToList();
        (await check.LinkedRecords.AsNoTracking().CountAsync(l => ids.Contains(l.RecordId))).Should().Be(spans.Count);
    }

    [Fact]
    public async Task Inside_the_scope_a_human_writer_is_refused_and_nothing_is_stored()
    {
        var tenant = await SeedTenantAsync();
        await using var provider = Provider(Human);
        var spans = Spans("refused");

        using (ArrayInsertScope.Open())
        {
            var insert = () => InsertAsync(provider, tenant, spans);
            await insert.Should().ThrowAsync<InvalidOperationException>();
        }

        await using var check = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        var ids = spans.Select(s => s.Id).ToList();
        (await check.StateSpans.AsNoTracking().AnyAsync(s => ids.Contains(s.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task Inside_the_scope_a_system_writers_rows_are_stored_as_a_save_stores_them()
    {
        var saved = await SeedTenantAsync();
        var arrays = await SeedTenantAsync();
        await using var provider = Provider(actor: null);

        await InsertAsync(provider, saved, Spans("same"));
        using (ArrayInsertScope.Open())
            await InsertAsync(provider, arrays, Spans("same"));

        var savedRows = await RowsAsync(provider, saved);
        savedRows.Should().HaveCount(3);
        (await RowsAsync(provider, arrays)).Should().Equal(savedRows);
    }

    /// <summary>The records a seed's treatments decompose into, with the lists that a row of them keeps.</summary>
    [Fact]
    public async Task Inside_the_scope_the_treatment_records_are_stored_with_the_lists_they_keep()
    {
        var tenant = await SeedTenantAsync();
        await using var provider = Provider(actor: null);
        var at = new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        Guid[] stayed = [Guid.CreateVersion7(), Guid.CreateVersion7()];
        using (ArrayInsertScope.Open())
        {
            await InsertRowsAsync(provider, tenant, new BolusEntity
            {
                Id = Guid.CreateVersion7(),
                Timestamp = at,
                EditedFields = ["Insulin", "Timestamp"],
                StayedCopyIds = stayed,
            });
            await InsertRowsAsync(provider, tenant, new CarbIntakeEntity { Id = Guid.CreateVersion7(), Timestamp = at });
            await InsertRowsAsync(provider, tenant, new BGCheckEntity { Id = Guid.CreateVersion7(), Timestamp = at });
            await InsertRowsAsync(provider, tenant, new DeviceEventEntity { Id = Guid.CreateVersion7(), Timestamp = at, EventType = "SiteChange" });
        }

        await using var db = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        var bolus = await db.Boluses.AsNoTracking().SingleAsync();
        bolus.EditedFields.Should().Equal("Insulin", "Timestamp");
        bolus.StayedCopyIds.Should().Equal(stayed);
        var carbs = await db.CarbIntakes.AsNoTracking().SingleAsync();
        carbs.EditedFields.Should().BeNull();
        carbs.StayedCopyIds.Should().BeNull();
        (await db.BGChecks.AsNoTracking().SingleAsync()).EditedFields.Should().BeNull();
        (await db.DeviceEvents.AsNoTracking().SingleAsync()).EditedFields.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inside_the_scope_a_bool_column_with_a_true_default_stores_what_a_save_stores(bool value)
    {
        var saved = await SeedTenantAsync();
        var arrays = await SeedTenantAsync();
        await using var provider = Provider(actor: null);

        await SaveSnapshotAsync(provider, saved, value);
        using (ArrayInsertScope.Open())
            await InsertSnapshotAsync(provider, arrays, value);

        var savedRow = await SnapshotAsync(provider, saved);
        savedRow.Should().Be(value);
        (await SnapshotAsync(provider, arrays)).Should().Be(savedRow);
    }

    [Fact]
    public async Task Inside_the_scope_a_health_series_write_whose_update_fails_stores_none_of_its_new_rows()
    {
        var tenant = await SeedTenantAsync();
        var at = DateTime.UtcNow.AddMinutes(-10);
        await using (var seed = TestContexts.Context(database.AppConnectionString, tenant))
        {
            seed.HeartRates.Add(new HeartRateEntity
            {
                Id = Guid.CreateVersion7(),
                Timestamp = at,
                Bpm = 60,
                DataSource = "watch",
                SyncIdentifier = "stored",
            });
            await seed.SaveChangesAsync();
        }

        await using var failing = TestContexts.Context(database.AppConnectionString, tenant, [new UpdatesFail()]);
        var repository = new HeartRateRepository(new TestNocturneDbContextFactory(failing), TimeProvider.System);
        using (ArrayInsertScope.Open())
        {
            var upsert = () => repository.UpsertAsync(
            [
                new HeartRate { Timestamp = at, Bpm = 90, DataSource = "watch", SyncIdentifier = "stored" },
                new HeartRate { Timestamp = at.AddMinutes(5), Bpm = 70, DataSource = "watch", SyncIdentifier = "new" },
            ]);
            await upsert.Should().ThrowAsync<DbUpdateException>();
        }

        await using var check = TestContexts.Context(database.AppConnectionString, tenant);
        (await check.HeartRates.AsNoTracking().AnyAsync(h => h.SyncIdentifier == "new"))
            .Should().BeFalse("the new row is inserted in the transaction the failed update rolled back");
    }

    [Fact]
    public async Task Inside_the_scope_a_health_series_array_insert_is_announced_once_it_is_committed()
    {
        var tenant = await SeedTenantAsync();
        await using var provider = Provider(actor: null);
        await using var scope = provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, tenant);
        var published = new PublishedTypes();
        var repository = new HeartRateRepository(
            scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>(), TimeProvider.System, published);
        var at = DateTime.UtcNow.AddMinutes(-10);

        using (ArrayInsertScope.Open())
        {
            await repository.UpsertAsync(
            [
                new HeartRate { Timestamp = at, Bpm = 70, DataSource = "watch", SyncIdentifier = "a" },
                new HeartRate { Timestamp = at.AddMinutes(1), Bpm = 71, DataSource = "watch", SyncIdentifier = "b" },
            ]);
        }

        published.Types.Should().Equal(typeof(HeartRate));
        await using var check = TestContexts.Context(database.AppConnectionString, tenant);
        (await check.HeartRates.AsNoTracking().CountAsync(h => h.DataSource == "watch")).Should().Be(2);
    }

    private sealed class PublishedTypes : IRecordChangePublisher
    {
        public List<Type> Types { get; } = [];

        public Task PublishAsync(RecordsChanged batch, CancellationToken ct)
        {
            Types.AddRange(batch.Changes.Select(c => c.RecordType));
            return Task.CompletedTask;
        }
    }

    private ServiceProvider Provider(IAuditContext? actor) =>
        TestContexts.BuildProvider(database.AppConnectionString, configure: services =>
        {
            services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
            if (actor is not null)
                services.AddScoped(_ => actor);
        });

    private static async Task InsertAsync(ServiceProvider provider, Guid tenant, List<StateSpanEntity> spans)
    {
        await using var scope = provider.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>()
            .CreateForTenantAsync(tenant);
        await db.ExecuteInTransactionAsync(
            token => db.InsertUnblockedAsync(
                spans, s => s.LegacyId,
                (_, _) => Task.FromResult(new RecreationBlocks<string>(new HashSet<string>(), new HashSet<string>())),
                token));
    }

    private static UploaderSnapshotEntity Snapshot(bool hasUploaderBlock) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc),
        LegacyId = "snapshot",
        HasUploaderBlock = hasUploaderBlock,
    };

    private static async Task SaveSnapshotAsync(ServiceProvider provider, Guid tenant, bool hasUploaderBlock)
    {
        await using var db = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        db.UploaderSnapshots.Add(Snapshot(hasUploaderBlock));
        await db.SaveChangesAsync();
    }

    private static async Task InsertSnapshotAsync(ServiceProvider provider, Guid tenant, bool hasUploaderBlock)
    {
        await using var db = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        await db.ExecuteInTransactionAsync(
            token => db.InsertUnblockedAsync(
                [Snapshot(hasUploaderBlock)], s => s.LegacyId,
                (_, _) => Task.FromResult(new RecreationBlocks<string>(new HashSet<string>(), new HashSet<string>())),
                token));
    }

    private static async Task InsertRowsAsync<T>(ServiceProvider provider, Guid tenant, params T[] rows)
        where T : class, IV4TimeSeriesEntity
    {
        await using var db = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        await db.InsertByArraysAsync(rows, CancellationToken.None);
    }

    private static async Task<bool> SnapshotAsync(ServiceProvider provider, Guid tenant)
    {
        await using var db = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        return await db.UploaderSnapshots.AsNoTracking().Select(s => s.HasUploaderBlock).SingleAsync();
    }

    /// <summary>The tenant's spans as stored, without the ids and stamps each write mints.</summary>
    private static async Task<List<string>> RowsAsync(ServiceProvider provider, Guid tenant)
    {
        await using var db = await provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(tenant);
        var rows = await db.Database
            .SqlQueryRaw<string>("SELECT to_jsonb(s)::text AS \"Value\" FROM state_spans s ORDER BY s.start_timestamp")
            .ToListAsync();
        return [.. rows.Select(row =>
        {
            var obj = JsonNode.Parse(row)!.AsObject();
            foreach (var key in Minted.Append("tenant_id"))
                obj.Remove(key);
            return obj.ToJsonString();
        })];
    }

    private static List<StateSpanEntity> Spans(string tag)
    {
        var start = new DateTime(2031, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        return
        [
            new() { Id = Guid.CreateVersion7(), Category = "PumpMode", State = "Automatic", StartTimestamp = start, Source = tag },
            new()
            {
                Id = Guid.CreateVersion7(), Category = "TempTarget", State = "Active", StartTimestamp = start.AddHours(1),
                EndTimestamp = start.AddHours(2), Source = tag, MetadataJson = "{\"targetTop\": 120}", LegacyId = $"{tag}-1",
            },
            new() { Id = Guid.CreateVersion7(), Category = "Override", State = "Custom", StartTimestamp = start.AddHours(3), Source = tag },
        ];
    }

    /// <summary>Fails every <c>UPDATE</c> a save sends.</summary>
    private sealed class UpdatesFail : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            IsUpdate(command) ? throw new InvalidOperationException("The update is refused.") : ValueTask.FromResult(result);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            IsUpdate(command) ? throw new InvalidOperationException("The update is refused.") : ValueTask.FromResult(result);

        private static bool IsUpdate(DbCommand command) =>
            command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.CreateVersion7();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"array-insert-{tenant:N}", "array-insert");
        return tenant;
    }
}
