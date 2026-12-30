using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>
/// A re-import release clears the blocks of the rows its selector names, in its own table, by source
/// or device or by writer grant, and the status-extras blocks under the correlations it clears.
/// </summary>
[Trait("Category", "Unit")]
public class RecreationBlockStoreReleaseTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000009");
    private static readonly Guid Grant = Guid.CreateVersion7();
    private static readonly Guid OtherGrant = Guid.CreateVersion7();

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly NocturneDbContext _context;

    public RecreationBlockStoreReleaseTests() => _context = _db.CreateContext();

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private string Table<TEntity>() => _context.Model.FindEntityType(typeof(TEntity))!.GetTableName()!;

    private void Block(string table, string key, string kind = RecreationBlockKind.LegacyId,
        string? dataSource = null, string? device = null, Guid? writer = null) =>
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = TenantId,
            RecordTable = table,
            KeyKind = kind,
            Key = key,
            DataSource = dataSource,
            Device = device,
            WriterGrantId = writer,
            DeletedAt = DateTime.UtcNow,
        });

    private async Task<List<string>> HeldAsync()
    {
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        return await _context.RecreationBlocks.Select(b => b.Key).OrderBy(k => k).ToListAsync();
    }

    [Fact]
    public async Task BySource_ReleasesTheTablesBlocksOfThatSourceOrDevice()
    {
        var boluses = Table<BolusEntity>();
        Block(boluses, "by-source", dataSource: "loop");
        Block(boluses, "by-device", dataSource: "nightscout", device: "loop");
        Block(boluses, "other-source", dataSource: "aaps");
        Block(Table<NoteEntity>(), "other-table", dataSource: "loop");
        await HeldAsync();

        await _context.ReleaseAsync<BolusEntity>(RecordSelector.ForSource("loop"));

        (await HeldAsync()).Should().Equal("other-source", "other-table");
    }

    [Fact]
    public async Task ByWriters_ReleasesTheTablesBlocksOfThoseGrants()
    {
        var boluses = Table<BolusEntity>();
        Block(boluses, "by-grant", writer: Grant);
        Block(boluses, "other-grant", writer: OtherGrant);
        Block(boluses, "no-grant", dataSource: "loop");
        await HeldAsync();

        await _context.ReleaseAsync<BolusEntity>(RecordSelector.ForWriters([Grant]));

        (await HeldAsync()).Should().Equal("no-grant", "other-grant");
    }

    [Fact]
    public async Task TheBlocksOfAStatusWithoutASnapshot_AreReleasedByTheSourceDeviceOrWriterTheyName()
    {
        var extras = Table<DeviceStatusExtrasEntity>();
        Block(extras, "a-source", RecreationBlockKind.Id, dataSource: "loop");
        Block(extras, "b-device", RecreationBlockKind.Id, device: "loop");
        Block(extras, "c-writer", RecreationBlockKind.Id, writer: Grant);
        Block(extras, "d-other", RecreationBlockKind.Id, dataSource: "aaps", device: "aaps", writer: OtherGrant);
        await HeldAsync();

        await _context.ReleaseAsync<DeviceStatusExtrasEntity>(RecordSelector.ForSource("loop"));
        (await HeldAsync()).Should().Equal("c-writer", "d-other");

        await _context.ReleaseAsync<DeviceStatusExtrasEntity>(RecordSelector.ForWriters([Grant]));
        (await HeldAsync()).Should().Equal("d-other");
    }

    [Fact]
    public async Task ARelease_ClearsTheStatusExtrasBlocksUnderItsCorrelations()
    {
        var statuses = Table<ApsSnapshotEntity>();
        var extras = Table<DeviceStatusExtrasEntity>();
        Block(statuses, "released-correlation", RecreationBlockKind.CorrelationId, dataSource: "loop");
        Block(statuses, "kept-correlation", RecreationBlockKind.CorrelationId, dataSource: "aaps");
        Block(extras, "released-correlation", RecreationBlockKind.CorrelationId);
        Block(extras, "kept-correlation", RecreationBlockKind.CorrelationId);
        Block(extras, "released-correlation", RecreationBlockKind.LegacyId);
        await HeldAsync();

        await _context.ReleaseAsync<ApsSnapshotEntity>(RecordSelector.ForSource("loop"));

        var held = await _context.RecreationBlocks.Select(b => new { b.RecordTable, b.KeyKind, b.Key }).ToListAsync();
        held.Should().BeEquivalentTo(
        [
            new { RecordTable = statuses, KeyKind = RecreationBlockKind.CorrelationId, Key = "kept-correlation" },
            new { RecordTable = extras, KeyKind = RecreationBlockKind.CorrelationId, Key = "kept-correlation" },
            new { RecordTable = extras, KeyKind = RecreationBlockKind.LegacyId, Key = "released-correlation" },
        ]);
    }
}
