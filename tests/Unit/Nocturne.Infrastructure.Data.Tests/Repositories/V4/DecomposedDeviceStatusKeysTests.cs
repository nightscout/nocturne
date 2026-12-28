using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// What is stored under a device status's id: an APS, a pump and an uploader snapshot, so each question spans
/// the three tables.
/// </summary>
[Trait("Category", "Unit")]
public class DecomposedDeviceStatusKeysTests : IDisposable
{
    private const string Connector = "nightscout-connector";
    private static readonly DateTime Stamp = new(2026, 10, 30, 9, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Guid _otherTenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public DecomposedDeviceStatusKeysTests() =>
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant, "site").SeedTenant(_otherTenant, "other");

    public void Dispose() => _db.Dispose();

    private DecomposedDeviceStatusKeys Keys() => new(new TestNocturneDbContextFactory(_db.CreateContext(_tenant)));

    private static T Row<T>(T row, string id, string? source, DateTime? at = null, string? fingerprint = null)
        where T : V4TimeSeriesEntityBase, IUpstreamFingerprinted
    {
        row.Id = Guid.CreateVersion7();
        row.LegacyId = id;
        row.DataSource = source;
        row.Timestamp = at ?? Stamp;
        row.UpstreamFingerprint = fingerprint;
        return row;
    }

    private static ApsSnapshotEntity Aps(string id, string? source = Connector, DateTime? at = null, string? fingerprint = null) =>
        Row(new ApsSnapshotEntity { AidAlgorithm = "Loop" }, id, source, at, fingerprint);

    private static PumpSnapshotEntity Pump(string id, string? source = Connector, DateTime? at = null, string? fingerprint = null) =>
        Row(new PumpSnapshotEntity(), id, source, at, fingerprint);

    private static UploaderSnapshotEntity Uploader(string id, string? source = Connector, DateTime? at = null, string? fingerprint = null) =>
        Row(new UploaderSnapshotEntity(), id, source, at, fingerprint);

    private async Task StoreAsync(Guid tenant, params V4TimeSeriesEntityBase[] rows)
    {
        await using var db = _db.CreateContext(tenant);
        foreach (var row in rows)
        {
            row.TenantId = tenant;
            db.Add(row);
        }

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ASnapshotOfAnyKindAndAnySourceHoldsItsId()
    {
        await StoreAsync(_tenant, Aps("aps"), Pump("pump", source: null), Uploader("uploader", "other"));
        await StoreAsync(_otherTenant, Pump("other-tenant"));

        (await Keys().GetHeldLegacyIdsAsync(["aps", "pump", "uploader", "absent", "other-tenant"])).Held
            .Should().BeEquivalentTo(["aps", "pump", "uploader"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeletedSnapshotHoldsItsIdOnlyWhenAPersonDeletedIt(bool byUser)
    {
        var deleted = Pump("deleted");
        deleted.TenantId = _tenant;
        deleted.DeletedAt = Stamp;
        await using (var db = _db.CreateContext(_tenant))
        {
            db.Add(deleted);
            db.Entry(deleted).Property("DeletedByUser").CurrentValue = byUser;
            await db.SaveChangesAsync();
        }

        var held = await Keys().GetHeldLegacyIdsAsync(["deleted"]);

        held.Held.Should().BeEquivalentTo(byUser ? ["deleted"] : Array.Empty<string>());
        held.DeletedByUser.Should().BeEquivalentTo(held.Held);
    }

    /// <summary>Write-back sends a uuid legacy id as its 24-hex prefix, the only name a copy without an identifier returns with.</summary>
    [Fact]
    public async Task TheWireFormOfAStoredUuidIsHeld()
    {
        const string uuid = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var wire = MongoObjectId.FromGuid(Guid.Parse(uuid));
        await StoreAsync(_tenant, Uploader(uuid, source: null));

        (await Keys().GetHeldLegacyIdsAsync([wire, "0198c2a41f3b7c2d9e55ffff"])).Held.Should().Contain(wire)
            .And.NotContain("0198c2a41f3b7c2d9e55ffff");
    }

    [Fact]
    public async Task FingerprintsAreReadAndStampedForTheSourcesSnapshotsOnly()
    {
        await StoreAsync(_tenant,
            Aps("id", fingerprint: "old"), Pump("id"), Uploader("id"), Pump("theirs", "uploader"), Pump("unsourced", source: null));
        await StoreAsync(_otherTenant, Pump("id"));
        var keys = Keys();

        (await keys.GetFingerprintsFromSourceAsync(Connector, ["id", "theirs", "unsourced", "absent"])).Should().ContainSingle()
            .Which.Value.Should().BeEquivalentTo(["old", null, null]);

        await keys.StampUnfingerprintedAsync(Connector, new Dictionary<string, string>
        {
            ["id"] = "new",
            ["theirs"] = "new",
            ["unsourced"] = "new",
        });

        await using var db = _db.CreateContext(_tenant);
        (await db.ApsSnapshots.Select(s => s.UpstreamFingerprint).ToListAsync()).Should().Equal("old");
        (await db.PumpSnapshots.ToDictionaryAsync(s => s.LegacyId!, s => s.UpstreamFingerprint))
            .Should().BeEquivalentTo(new Dictionary<string, string?> { ["id"] = "new", ["theirs"] = null, ["unsourced"] = null });
        (await db.UploaderSnapshots.Select(s => s.UpstreamFingerprint).ToListAsync()).Should().Equal("new");
        await using var other = _db.CreateContext(_otherTenant);
        (await other.PumpSnapshots.Select(s => s.UpstreamFingerprint).ToListAsync()).Should().Equal([(string?)null]);
    }

    [Fact]
    public async Task AFinishedWriteStampsOnlyTheSnapshotsItMarked()
    {
        const string underWay = IDecomposedDeviceStatusKeys.WriteUnderWay;
        await StoreAsync(_tenant,
            Aps("id", fingerprint: underWay), Pump("id"), Uploader("id", fingerprint: "old"), Pump("other", fingerprint: underWay),
            Pump("second", fingerprint: underWay));

        await Keys().FinishWriteAsync(
            Connector, new Dictionary<string, string> { ["id"] = "new", ["second"] = "newer" });

        await using var db = _db.CreateContext(_tenant);
        (await db.ApsSnapshots.Select(s => s.UpstreamFingerprint).ToListAsync()).Should().Equal("new");
        (await db.PumpSnapshots.ToDictionaryAsync(s => s.LegacyId!, s => s.UpstreamFingerprint))
            .Should().BeEquivalentTo(new Dictionary<string, string?> { ["id"] = null, ["other"] = underWay, ["second"] = "newer" });
        (await db.UploaderSnapshots.Select(s => s.UpstreamFingerprint).ToListAsync()).Should().Equal("old");
    }

    [Fact]
    public async Task StoredIdsAreTheSourcesStatusesInTheWindowOnly()
    {
        var (from, to) = (Stamp.AddHours(-2), Stamp.AddHours(2));
        await StoreAsync(_tenant,
            Aps("both"), Pump("both"), Aps("aps-at-from", at: from), Pump("pump-at-to", at: to), Uploader("uploader"),
            Aps("early", at: from.AddMinutes(-1)), Pump("late", at: to.AddMinutes(1)), Uploader("theirs", "uploader"));

        (await Keys().GetStoredFromSourceAsync(Connector, from, to)).Should().BeEquivalentTo(new Dictionary<string, DateTime>
        {
            ["both"] = Stamp,
            ["aps-at-from"] = from,
            ["pump-at-to"] = to,
            ["uploader"] = Stamp,
        });
    }
}
