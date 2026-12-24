using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// What a create that matches a stored row on its sync key does to the row's <c>device_id</c>, the pump or uploader the
/// server found by its serial: a record that names none keeps it, and one that names another replaces it.
/// <see cref="SyncUpsertDeviceLinkTests"/> states the same of the patient device.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class SyncUpsertDeviceIdTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly DateTime T0 = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Pump = Guid.Parse("00000000-0000-7000-8000-000000000001");
    private static readonly Guid OtherPump = Guid.Parse("00000000-0000-7000-8000-000000000002");
    private const string Source = "aaps";
    private const string Key = "sync-1";
    private static readonly Guid OnceId = Guid.Parse("00000000-0000-7000-8000-000000000003");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;

    public SyncUpsertDeviceIdTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Tenant, "tenant-b");
        _context = _db.CreateContext();
        foreach (var id in new[] { Pump, OtherPump })
            _context.Devices.Add(new DeviceEntity
            {
                Id = id,
                Category = nameof(DeviceCategory.InsulinPump),
                Type = "Acme",
                Serial = id.ToString(),
                FirstSeenTimestamp = T0,
                LastSeenTimestamp = T0,
            });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private interface IWriter
    {
        Task CreateAsync(Guid? device);
        Task BulkCreateAsync(params Guid?[] devices);
        Task UpsertByLegacyIdAsync(Guid? device);
        Task CreateOnceAsync(Guid? device, bool repeat);
        Task ImportAsync(params (string LegacyId, Guid? Device)[] documents);
        Guid? Stored();
    }

    private sealed class Writer<TModel, TEntity>(
        SqliteTestDatabase db, SyncUpsertRepositoryBase<TModel, TEntity> repository, Func<Guid?, TModel> record) : IWriter
        where TModel : class, IV4Record
        where TEntity : class, IV4TimeSeriesEntity, IAuditable, ISystemTimestamped, ISyncDedupable, IDeviceLinkedEntity
    {
        public Task CreateAsync(Guid? device) => repository.CreateAsync(record(device), WriteOrigin.Live);

        public Task BulkCreateAsync(params Guid?[] devices) =>
            repository.BulkCreateAsync(devices.Select(record), WriteOrigin.Live);

        public Task UpsertByLegacyIdAsync(Guid? device)
        {
            var model = record(device);
            model.LegacyId = "legacy-1";
            return repository.BulkUpsertAsync([model], WriteOrigin.Live);
        }

        public async Task ImportAsync(params (string LegacyId, Guid? Device)[] documents)
        {
            using var import = NightscoutImport.Begin();
            await repository.BulkCreateAsync(documents.Select(document =>
            {
                var model = record(document.Device);
                model.LegacyId = document.LegacyId;
                return model;
            }), WriteOrigin.Backfill);
        }

        public Task CreateOnceAsync(Guid? device, bool repeat)
        {
            var model = record(device);
            model.Id = OnceId;
            typeof(TModel).GetProperty("SyncIdentifier")!.SetValue(model, null);
            if (repeat)
                model.Timestamp = T0.AddMinutes(1);
            return repository.CreateOnceAsync(model, repeat, WriteOrigin.Live);
        }

        public Guid? Stored()
        {
            using var ctx = db.CreateContext();
            return ctx.Set<TEntity>().AsNoTracking().Single().DeviceId;
        }
    }

    private static readonly Dictionary<string, Func<SyncUpsertDeviceIdTests, IWriter>> Writers = new()
    {
        [nameof(Bolus)] = t => t.Over(
            new BolusRepository(t.Factory, Linker, Audit, NullLogger<BolusRepository>.Instance),
            device => new Bolus { Timestamp = T0, Insulin = 1, DataSource = Source, SyncIdentifier = Key, DeviceId = device }),
        [nameof(TempBasal)] = t => t.Over(
            new TempBasalRepository(t.Factory, Linker, Audit, NullLogger<TempBasalRepository>.Instance),
            device => new TempBasal { StartTimestamp = T0, Rate = 1, Origin = TempBasalOrigin.Algorithm, DataSource = Source, SyncIdentifier = Key, DeviceId = device }),
        [nameof(DeviceEvent)] = t => t.Over(
            new DeviceEventRepository(t.Factory, Linker, Audit, NullLogger<DeviceEventRepository>.Instance),
            device => new DeviceEvent { Timestamp = T0, EventType = DeviceEventType.SiteChange, DataSource = Source, SyncIdentifier = Key, DeviceId = device }),
        [nameof(ProfileActivation)] = t => t.Over(
            new ProfileActivationRepository(t.Factory, Audit, NullLogger<ProfileActivationRepository>.Instance),
            device => new ProfileActivation { StartTimestamp = T0, BaseProfileName = "Weekday", DataSource = Source, SyncIdentifier = Key, DeviceId = device }),
        [nameof(PumpSnapshot)] = t => t.Over(
            new PumpSnapshotRepository(t.Factory, Audit, NullLogger<PumpSnapshotRepository>.Instance),
            device => new PumpSnapshot { Timestamp = T0, Reservoir = 40, DataSource = Source, SyncIdentifier = Key, DeviceId = device }),
        [nameof(ApsSnapshot)] = t => t.Over(
            new ApsSnapshotRepository(t.Factory, Audit, NullLogger<ApsSnapshotRepository>.Instance),
            device => new ApsSnapshot { Timestamp = T0, DataSource = Source, SyncIdentifier = Key, DeviceId = device }),
        [nameof(UploaderSnapshot)] = t => t.Over(
            new UploaderSnapshotRepository(t.Factory, Audit, NullLogger<UploaderSnapshotRepository>.Instance),
            device => new UploaderSnapshot { Timestamp = T0, Battery = 80, DataSource = Source, SyncIdentifier = Key, DeviceId = device }),
    };

    private static IDuplicateLinker Linker => new Mock<IDuplicateLinker>().Object;
    private static TestAuditActor Audit => new();
    private TestNocturneDbContextFactory Factory => new(_context);

    private Writer<TModel, TEntity> Over<TModel, TEntity>(
        SyncUpsertRepositoryBase<TModel, TEntity> repository, Func<Guid?, TModel> record)
        where TModel : class, IV4Record
        where TEntity : class, IV4TimeSeriesEntity, IAuditable, ISystemTimestamped, ISyncDedupable, IDeviceLinkedEntity =>
        new(_db, repository, record);

    public static TheoryData<string> Types => [.. Writers.Keys];

    public static TheoryData<string, bool> TypesByPath
    {
        get
        {
            var cases = new TheoryData<string, bool>();
            foreach (var type in Writers.Keys)
            {
                cases.Add(type, false);
                cases.Add(type, true);
            }
            return cases;
        }
    }

    private static Task SendAsync(IWriter writer, bool bulk, Guid? device) =>
        bulk ? writer.BulkCreateAsync(device) : writer.CreateAsync(device);

    [Fact]
    public void EveryUpsertedTypeWithADeviceIdIsCovered()
    {
        var upserted = typeof(SyncUpsertRepositoryBase<,>).Assembly.GetTypes()
            .Where(t => t.BaseType is { IsGenericType: true } b && b.GetGenericTypeDefinition() == typeof(SyncUpsertRepositoryBase<,>))
            .Select(t => t.BaseType!.GetGenericArguments())
            .Where(pair => pair[1].GetProperty(nameof(IDeviceLinkedEntity.DeviceId)) is not null)
            .ToList();

        upserted.Select(pair => pair[0].Name).Should().BeEquivalentTo(Writers.Keys);
        upserted.Should().OnlyContain(pair => typeof(IDeviceLinkedEntity).IsAssignableFrom(pair[1]));
    }

    [Theory]
    [MemberData(nameof(TypesByPath))]
    public async Task AResendThatNamesNoDevice_KeepsTheStoredOne(string type, bool bulk)
    {
        var writer = Writers[type](this);
        await writer.CreateAsync(Pump);

        await SendAsync(writer, bulk, null);

        writer.Stored().Should().Be(Pump);
    }

    [Theory]
    [MemberData(nameof(TypesByPath))]
    public async Task AResendThatNamesADevice_ReplacesTheStoredOne(string type, bool bulk)
    {
        var writer = Writers[type](this);
        await writer.CreateAsync(Pump);

        await SendAsync(writer, bulk, OtherPump);

        writer.Stored().Should().Be(OtherPump);
    }

    [Theory]
    [MemberData(nameof(Types))]
    public async Task AKeyRepeatedInABatch_KeepsTheDeviceOfAnEarlierRecord(string type)
    {
        var writer = Writers[type](this);

        await writer.BulkCreateAsync(OtherPump, Pump, null);

        writer.Stored().Should().Be(Pump);
    }

    /// <summary>Of two documents of a Nightscout with one key the newest is kept, also when it is read first.</summary>
    [Fact]
    public async Task TheNewestDocumentOfAKey_KeepsItsOwnDevice_AndElseTakesTheOneOfTheOther()
    {
        const string newer = "6a0000020000000000000000", older = "6a0000010000000000000000";
        var writer = Writers[nameof(Bolus)](this);

        await writer.ImportAsync((newer, Pump), (older, OtherPump));
        writer.Stored().Should().Be(Pump);

        _context.Boluses.ExecuteDelete();
        await writer.ImportAsync((newer, null), (older, OtherPump));
        writer.Stored().Should().Be(OtherPump);
    }

    [Theory]
    [MemberData(nameof(Types))]
    public async Task ARepeatedCreateThatNamesNoDevice_KeepsTheStoredOne(string type)
    {
        var writer = Writers[type](this);
        await writer.CreateOnceAsync(Pump, repeat: false);

        await writer.CreateOnceAsync(null, repeat: true);

        writer.Stored().Should().Be(Pump);
    }

    [Theory]
    [MemberData(nameof(Types))]
    public async Task AResendByLegacyIdThatNamesNoDevice_KeepsTheStoredOne(string type)
    {
        var writer = Writers[type](this);
        await writer.UpsertByLegacyIdAsync(Pump);

        await writer.UpsertByLegacyIdAsync(null);
        writer.Stored().Should().Be(Pump);

        await writer.UpsertByLegacyIdAsync(OtherPump);
        writer.Stored().Should().Be(OtherPump);
    }
}
