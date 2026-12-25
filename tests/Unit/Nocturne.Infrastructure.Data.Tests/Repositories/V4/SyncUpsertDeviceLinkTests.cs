using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// What a create that matches a stored row on its sync key does to the row's patient device: a null keeps
/// it, <see cref="PatientDeviceIds.None"/> clears it and a named device replaces it, on the single and the
/// batch path of every record type that has one.
/// </summary>
/// <remarks>SQLite, so a link that names no device fails its foreign key instead of being stored.</remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class SyncUpsertDeviceLinkTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly DateTime T0 = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Worn = Guid.Parse("00000000-0000-7000-8000-000000000001");
    private static readonly Guid Other = Guid.Parse("00000000-0000-7000-8000-000000000002");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;

    public SyncUpsertDeviceLinkTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Tenant, "tenant-b");
        _context = _db.CreateContext();
        foreach (var id in new[] { Worn, Other })
            _context.PatientDevices.Add(new PatientDeviceEntity
            {
                Id = id,
                DeviceCategory = nameof(DeviceCategory.CGM),
                Manufacturer = "Acme",
                Model = "One",
                IsCurrent = true,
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
        Task<Guid?> CreateAsync(Guid? link);
        Task<IReadOnlyList<Guid?>> BulkCreateAsync(params Guid?[] links);
        Task<Guid?> UpdateAsync(Guid? link);
        Guid? StoredLink();
    }

    private sealed class Writer<TModel, TEntity>(
        SqliteTestDatabase db, SyncUpsertRepositoryBase<TModel, TEntity> repository, Func<TModel> record) : IWriter
        where TModel : class, IV4Record, IPatientDeviceLinked
        where TEntity : class, IV4TimeSeriesEntity, IAuditable, ISystemTimestamped, ISyncDedupable, IPatientDeviceLinkedEntity
    {
        private TModel Record(Guid? link)
        {
            var model = record();
            model.PatientDeviceId = link;
            return model;
        }

        public async Task<Guid?> CreateAsync(Guid? link) =>
            (await repository.CreateAsync(Record(link), WriteOrigin.Live)).PatientDeviceId;

        public async Task<IReadOnlyList<Guid?>> BulkCreateAsync(params Guid?[] links) =>
            [.. (await repository.BulkCreateAsync(links.Select(Record), WriteOrigin.Live)).Select(r => r.PatientDeviceId)];

        public async Task<Guid?> UpdateAsync(Guid? link)
        {
            Guid id;
            using (var ctx = db.CreateContext())
                id = ctx.Set<TEntity>().Single().Id;
            return (await repository.UpdateAsync(id, Record(link), WriteOrigin.Live)).PatientDeviceId;
        }

        public Guid? StoredLink()
        {
            using var ctx = db.CreateContext();
            return ctx.Set<TEntity>().AsNoTracking().Single().PatientDeviceId;
        }
    }

    private const string Source = "aaps";
    private const string Key = "sync-1";

    private static readonly Dictionary<string, Func<SyncUpsertDeviceLinkTests, IWriter>> Writers = new()
    {
        [nameof(SensorGlucose)] = t => t.Over(
            new SensorGlucoseRepository(t.Factory, Linker, Audit, NullLogger<SensorGlucoseRepository>.Instance, new FakeTimeProvider(T0)),
            () => new SensorGlucose { Timestamp = T0, Mgdl = 120, DataSource = Source, SyncIdentifier = Key }),
        [nameof(Bolus)] = t => t.Over(
            new BolusRepository(t.Factory, Linker, Audit, NullLogger<BolusRepository>.Instance),
            () => new Bolus { Timestamp = T0, Insulin = 1, DataSource = Source, SyncIdentifier = Key }),
        [nameof(TempBasal)] = t => t.Over(
            new TempBasalRepository(t.Factory, Linker, Audit, NullLogger<TempBasalRepository>.Instance),
            () => new TempBasal { StartTimestamp = T0, Rate = 1, Origin = TempBasalOrigin.Algorithm, DataSource = Source, SyncIdentifier = Key }),
        [nameof(DeviceEvent)] = t => t.Over(
            new DeviceEventRepository(t.Factory, Linker, Audit, NullLogger<DeviceEventRepository>.Instance),
            () => new DeviceEvent { Timestamp = T0, EventType = DeviceEventType.SiteChange, DataSource = Source, SyncIdentifier = Key }),
        [nameof(BasalInjection)] = t => t.Over(
            new BasalInjectionRepository(t.Factory, Audit, NullLogger<BasalInjectionRepository>.Instance),
            () => new BasalInjection { Timestamp = T0, Units = 10, DataSource = Source, SyncIdentifier = Key }),
        [nameof(ProfileActivation)] = t => t.Over(
            new ProfileActivationRepository(t.Factory, Audit, NullLogger<ProfileActivationRepository>.Instance),
            () => new ProfileActivation { StartTimestamp = T0, BaseProfileName = "Weekday", DataSource = Source, SyncIdentifier = Key }),
        [nameof(PumpSnapshot)] = t => t.Over(
            new PumpSnapshotRepository(t.Factory, Audit, NullLogger<PumpSnapshotRepository>.Instance),
            () => new PumpSnapshot { Timestamp = T0, Reservoir = 40, DataSource = Source, SyncIdentifier = Key }),
        [nameof(ApsSnapshot)] = t => t.Over(
            new ApsSnapshotRepository(t.Factory, Audit, NullLogger<ApsSnapshotRepository>.Instance),
            () => new ApsSnapshot { Timestamp = T0, DataSource = Source, SyncIdentifier = Key }),
    };

    private static IDuplicateLinker Linker => new Mock<IDuplicateLinker>().Object;
    private static TestAuditActor Audit => new();
    private TestNocturneDbContextFactory Factory => new(_context);

    private Writer<TModel, TEntity> Over<TModel, TEntity>(
        SyncUpsertRepositoryBase<TModel, TEntity> repository, Func<TModel> record)
        where TModel : class, IV4Record, IPatientDeviceLinked
        where TEntity : class, IV4TimeSeriesEntity, IAuditable, ISystemTimestamped, ISyncDedupable, IPatientDeviceLinkedEntity =>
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

    private static async Task<Guid?> SendAsync(IWriter writer, bool bulk, Guid? link) =>
        bulk ? (await writer.BulkCreateAsync(link)).Should().ContainSingle().Subject : await writer.CreateAsync(link);

    [Fact]
    public void EveryUpsertedTypeWithADeviceIsCovered()
    {
        var upserted = typeof(SyncUpsertRepositoryBase<,>).Assembly.GetTypes()
            .Where(t => t.BaseType is { IsGenericType: true } b && b.GetGenericTypeDefinition() == typeof(SyncUpsertRepositoryBase<,>))
            .Select(t => t.BaseType!.GetGenericArguments())
            .Where(pair => pair[1].GetProperty(nameof(IPatientDeviceLinkedEntity.PatientDeviceId)) is not null)
            .ToList();

        upserted.Select(pair => pair[0].Name).Should().BeEquivalentTo(Writers.Keys);
        upserted.Should().OnlyContain(pair => typeof(IPatientDeviceLinkedEntity).IsAssignableFrom(pair[1]));
    }

    [Theory]
    [MemberData(nameof(TypesByPath))]
    public async Task AResendWithoutADevice_KeepsTheStoredLink(string type, bool bulk)
    {
        var writer = Writers[type](this);
        await writer.CreateAsync(Worn);

        (await SendAsync(writer, bulk, null)).Should().Be(Worn);
        writer.StoredLink().Should().Be(Worn);
    }

    [Theory]
    [MemberData(nameof(TypesByPath))]
    public async Task AResendThatStatesNoDevice_ClearsTheStoredLink(string type, bool bulk)
    {
        var writer = Writers[type](this);
        await writer.CreateAsync(Worn);

        (await SendAsync(writer, bulk, PatientDeviceIds.None)).Should().BeNull();
        writer.StoredLink().Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(TypesByPath))]
    public async Task AResendThatNamesADevice_ReplacesTheStoredLink(string type, bool bulk)
    {
        var writer = Writers[type](this);
        await writer.CreateAsync(Worn);

        (await SendAsync(writer, bulk, Other)).Should().Be(Other);
        writer.StoredLink().Should().Be(Other);
    }

    [Theory]
    [MemberData(nameof(TypesByPath))]
    public async Task ANewRecordThatStatesNoDevice_IsStoredWithoutOne(string type, bool bulk)
    {
        var writer = Writers[type](this);

        (await SendAsync(writer, bulk, PatientDeviceIds.None)).Should().BeNull();
        writer.StoredLink().Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Types))]
    public async Task AnUpdateThatStatesNoDevice_ClearsTheStoredLink(string type)
    {
        var writer = Writers[type](this);
        await writer.CreateAsync(Worn);

        (await writer.UpdateAsync(PatientDeviceIds.None)).Should().BeNull();
        writer.StoredLink().Should().BeNull();
    }

    /// <summary>An update by id is the whole record, so unlike a resend it does not keep what it leaves out.</summary>
    [Theory]
    [MemberData(nameof(Types))]
    public async Task AnUpdateWithoutADevice_ClearsTheStoredLink(string type)
    {
        var writer = Writers[type](this);
        await writer.CreateAsync(Worn);

        (await writer.UpdateAsync(null)).Should().BeNull();
        writer.StoredLink().Should().BeNull();
    }

    /// <summary>A key repeated in one batch reads as its records would one request at a time.</summary>
    [Theory]
    [MemberData(nameof(Types))]
    public async Task AKeyRepeatedInABatch_KeepsTheLinkOfAnEarlierRecord(string type)
    {
        var writer = Writers[type](this);
        await writer.CreateAsync(Other);

        (await writer.BulkCreateAsync(Worn, null)).Should().Equal(Worn);
        (await writer.BulkCreateAsync(Other, PatientDeviceIds.None, null)).Should().Equal((Guid?)null);
        writer.StoredLink().Should().BeNull();
    }
}
