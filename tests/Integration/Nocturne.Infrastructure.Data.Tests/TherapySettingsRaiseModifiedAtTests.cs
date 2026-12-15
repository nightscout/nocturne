using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// <see cref="TherapySettingsRepository.RaiseModifiedAtAsync"/> against PostgreSQL as <c>nocturne_app</c>.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class TherapySettingsRaiseModifiedAtTests(RlsCompletenessFixture fx)
{
    private static readonly DateTime At = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Stamped = new(2026, 6, 2, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task RaisesTheLiveRowsNamed_ToNow_AndLeavesTheOthersAndTheDeleted()
    {
        await using var store = await OpenAsync();
        var raised = Row(store.Tenant, "Raised");
        var other = Row(store.Tenant, "Other");
        var deleted = Row(store.Tenant, "Deleted");
        deleted.DeletedAt = Stamped;
        store.Context.TherapySettings.AddRange(raised, other, deleted);
        await store.Context.SaveChangesAsync();
        await store.Context.TherapySettings.IgnoreQueryFilters()
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.SysUpdatedAt, Stamped));
        store.Context.ChangeTracker.Clear();
        var published = new PublishedTypes();

        await Repository(store, published).RaiseModifiedAtAsync([raised.Id, deleted.Id]);

        var stamps = await store.Context.TherapySettings.IgnoreQueryFilters().AsNoTracking()
            .ToDictionaryAsync(e => e.ProfileName, e => e.SysUpdatedAt);
        stamps["Raised"].Should().BeAfter(Stamped);
        stamps["Other"].Should().Be(Stamped);
        stamps["Deleted"].Should().Be(Stamped, "a deleted row's stamp is its delete's");
        published.Types.Should().Equal(typeof(TherapySettings));
    }

    [Fact]
    public async Task NamingNoRows_RunsNoStatement_AndPublishesNothing()
    {
        await using var store = await OpenAsync();
        var published = new PublishedTypes();
        store.Statements.Clear();

        await Repository(store, published).RaiseModifiedAtAsync([]);

        store.Statements.All.Should().BeEmpty();
        published.Types.Should().BeEmpty();
    }

    private static TherapySettingsRepository Repository(Store store, IRecordChangePublisher changes) =>
        new(store.Factory, new SystemAuditContext(), NullLogger<TherapySettingsRepository>.Instance, changes);

    private static TherapySettingsEntity Row(Guid tenant, string profileName) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Timestamp = At,
        ProfileName = profileName,
    };

    private async Task<Store> OpenAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var migrator = await fx.OpenMigratorConnectionAsync())
            await migrator.SeedTenantAsync(tenant, $"tsr-{tenant:N}", "therapy-settings-raise");

        var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);

        var statements = new StatementRecorder();
        var context = TestContexts.ContextOver(conn, tenant, statements);
        return new Store(conn, context, tenant, statements);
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

    private sealed class Store(
        NpgsqlConnection connection, NocturneDbContext context, Guid tenant, StatementRecorder statements)
        : IAsyncDisposable
    {
        public Guid Tenant { get; } = tenant;
        public StatementRecorder Statements { get; } = statements;
        public NocturneDbContext Context { get; } = context;
        public INocturneDbContextFactory Factory { get; } = new TestNocturneDbContextFactory(context);

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
