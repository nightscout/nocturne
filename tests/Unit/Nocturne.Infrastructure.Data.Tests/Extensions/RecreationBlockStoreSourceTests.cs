using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>
/// The block insert <see cref="RecreationBlockStore"/> builds for a table: one key per identity the
/// table carries, its source from <c>data_source</c> or else <c>source</c>, and every column read
/// off the deleted row's alias.
/// </summary>
[Trait("Category", "Unit")]
public class RecreationBlockStoreSourceTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.NewGuid());
    private readonly NocturneDbContext _context;

    public RecreationBlockStoreSourceTests() => _context = _db.CreateContext();

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private RecreationBlockStore.Source For<TEntity>() =>
        RecreationBlockStore.Source.For(_context.Model.FindEntityType(typeof(TEntity))!);

    private static string Insert(RecreationBlockStore.Source source, bool userDeletesOnly = false) =>
        source.InsertFrom("doomed", "{1}", userDeletesOnly);

    [Fact]
    public void ASyncedTable_BlocksItsIdentitiesWithItsSourceDeviceAndWriter()
    {
        var source = For<BodyWeightEntity>();

        source.Columns.Should().BeEquivalentTo("original_id", "data_source", "sync_identifier", "device", "writer_grant_id");
        Insert(source).Should()
            .Contain($"('{RecreationBlockKind.Id}', d.id::text)").And
            .Contain($"('{RecreationBlockKind.OriginalId}', NULLIF(d.original_id, ''))").And
            .Contain($"('{RecreationBlockKind.SyncKey}', NULLIF(d.data_source, '') || '|' || NULLIF(d.sync_identifier, ''))").And
            .Contain("'body_weights', k.kind, k.key, d.data_source, d.device, d.writer_grant_id, d.deleted_at").And
            .NotContain(RecreationBlockKind.ExternalKey);
    }

    [Fact]
    public void ATableWithoutADataSource_TakesItsSourceColumn()
    {
        var source = For<StateSpanEntity>();

        source.Columns.Should().Contain("source").And.NotContain("data_source");
        Insert(source).Should()
            .Contain("'state_spans', k.kind, k.key, d.source, NULL::text, d.writer_grant_id").And
            .Contain($"('{RecreationBlockKind.LegacyId}', NULLIF(d.original_id, ''))", "a span keeps its legacy id in original_id").And
            .NotContain(RecreationBlockKind.SyncKey);
    }

    /// <summary>The re-creation check of a session asks by the platform that recorded it, which its key holds.</summary>
    [Fact]
    public void ASleepSession_TakesItsPlatformAndNotItsConnector()
    {
        var source = For<SleepSessionEntity>();

        source.Columns.Should().Contain("source").And.NotContain("data_source");
        Insert(source).Should().Contain("'sleep_sessions', k.kind, k.key, d.source, ");
    }

    [Fact]
    public void ATableWithAnExternalIdentity_BlocksItsExternalKey()
    {
        var source = For<FoodEntity>();

        source.Columns.Should().Contain(["external_source", "external_id"]);
        Insert(source).Should()
            .Contain($"('{RecreationBlockKind.ExternalKey}', NULLIF(d.external_source, '') || '|' || NULLIF(d.external_id, ''))").And
            .Contain("'foods', k.kind, k.key, d.external_source, NULL::text, NULL::uuid");
    }

    [Fact]
    public void ATableWithACorrelation_BlocksItsCorrelation()
    {
        var source = For<BGCheckEntity>();

        source.Columns.Should().Contain("correlation_id");
        Insert(source).Should().Contain(
            $"('{RecreationBlockKind.CorrelationId}', NULLIF(d.correlation_id, '00000000-0000-0000-0000-000000000000'::uuid)::text)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyAUserDeleteOnlyInsert_FiltersOnWhoDeleted(bool userDeletesOnly) =>
        Insert(For<BodyWeightEntity>(), userDeletesOnly).Contains("AND d.deleted_by_user").Should().Be(userDeletesOnly);
}
