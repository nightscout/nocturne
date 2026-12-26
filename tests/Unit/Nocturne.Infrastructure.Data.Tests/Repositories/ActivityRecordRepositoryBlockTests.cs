using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A heart rate or step count whose row was purged or erased leaves a block: the activity write
/// answers it as one the user deleted, by its id, the id derived from it or its sync key, and the
/// v1 probe reports it, so the write and the probe agree.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class ActivityRecordRepositoryBlockTests : IDisposable
{
    private const string ActivityId = "a0000000000000000000000a";

    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private static readonly DateTime At = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly ActivityRecordRepository _activity;

    public ActivityRecordRepositoryBlockTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _activity = new ActivityRecordRepository(new TestNocturneDbContextFactory(_context), TimeProvider.System);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private string Table<TEntity>() => _context.Model.FindEntityType(typeof(TEntity))!.GetTableName()!;

    private async Task BlockAsync(string table, string kind, string key)
    {
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = TenantId,
            RecordTable = table,
            KeyKind = kind,
            Key = key,
            DeletedAt = At,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private Task<ActivitySeriesWrites> WriteAsync(params HeartRate[] heartRates) =>
        _activity.WriteHealthSeriesAsync([.. heartRates.Select((h, i) => (i, h))], []);

    private static HeartRate WithId(string id) => new() { Id = id, Timestamp = At, Bpm = 70 };

    private static HeartRate WithSyncKey(string syncIdentifier) =>
        new() { Timestamp = At, Bpm = 70, DataSource = "watch", SyncIdentifier = syncIdentifier };

    [Fact]
    public async Task ABlockedOriginalId_IsDeletedByTheUserForTheWriteAndTheProbe()
    {
        await BlockAsync(Table<HeartRateEntity>(), RecreationBlockKind.OriginalId, ActivityId);

        var written = await WriteAsync(WithId(ActivityId), WithId("b0000000000000000000000b"));

        written.HeartRateWrites.DeletedByUser.Should().Equal(0);
        written.HeartRateWrites.Created.Select(c => c.Index).Should().Equal(1);
        (await _activity.IsDeletedByUserAsync(ActivityId)).Should().BeTrue();
        (await _activity.IsDeletedByUserAsync("b0000000000000000000000b")).Should().BeFalse();
    }

    [Fact]
    public async Task ABlockOfTheDerivedRowId_IsDeletedByTheUserForTheWriteAndTheProbe()
    {
        await BlockAsync(Table<StepCountEntity>(), RecreationBlockKind.Id, RecordIdKey.ParseIdToGuid(ActivityId).ToString());
        await BlockAsync(Table<HeartRateEntity>(), RecreationBlockKind.Id, RecordIdKey.ParseIdToGuid(ActivityId).ToString());

        (await WriteAsync(WithId(ActivityId))).HeartRateWrites.DeletedByUser.Should().Equal(0);
        (await _activity.IsDeletedByUserAsync(ActivityId)).Should().BeTrue();
    }

    [Fact]
    public async Task ABlockedSyncKey_IsDeletedByTheUser()
    {
        await BlockAsync(Table<HeartRateEntity>(), RecreationBlockKind.SyncKey, "watch|beat-1");

        var written = await WriteAsync(WithSyncKey("beat-1"), WithSyncKey("beat-2"));

        written.HeartRateWrites.DeletedByUser.Should().Equal(0);
        written.HeartRateWrites.Created.Select(c => c.Index).Should().Equal(1);
    }

    private async Task SeedHeartRateAsync(DateTime? deletedAt)
    {
        _context.HeartRates.Add(new HeartRateEntity
        {
            Id = RecordIdKey.ParseIdToGuid(ActivityId),
            TenantId = TenantId,
            OriginalId = ActivityId,
            Timestamp = At,
            Bpm = 60,
            DeletedAt = deletedAt,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task ALiveRowOnABlockedId_IsUpdatedInPlace()
    {
        await SeedHeartRateAsync(deletedAt: null);
        await BlockAsync(Table<HeartRateEntity>(), RecreationBlockKind.OriginalId, ActivityId);

        var written = await WriteAsync(WithId(ActivityId));

        written.HeartRateWrites.DeletedByUser.Should().BeEmpty();
        (await _context.HeartRates.SingleAsync()).Bpm.Should().Be(70);
    }

    [Fact]
    public async Task ARowTheSystemDeletedOnABlockedId_IsNotRevived()
    {
        await SeedHeartRateAsync(deletedAt: At);
        await BlockAsync(Table<HeartRateEntity>(), RecreationBlockKind.OriginalId, ActivityId);

        (await WriteAsync(WithId(ActivityId))).HeartRateWrites.DeletedByUser.Should().Equal(0);
        (await _context.HeartRates.IncludingDeleted().SingleAsync()).DeletedAt.Should().NotBeNull();
    }

    private static readonly Guid SessionId = Guid.Parse("0198a000-0000-7000-8000-0000000000e1");

    private async Task DeleteSleepAsync(string source, bool purged, bool byUser = true)
    {
        if (purged)
        {
            foreach (var (kind, key) in new[] { (RecreationBlockKind.OriginalId, ActivityId), (RecreationBlockKind.Id, SessionId.ToString()) })
                _context.RecreationBlocks.Add(new RecreationBlockEntity
                {
                    TenantId = TenantId, RecordTable = Table<SleepSessionEntity>(), KeyKind = kind, Key = key, DataSource = source, DeletedAt = At,
                });
        }
        else
        {
            var session = Session(source, SessionId);
            session.DeletedAt = At;
            _context.Add(session);
            _context.Entry(session).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = byUser;
        }

        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private static SleepSessionEntity Session(string source, Guid id) => new()
    {
        Id = id, TenantId = TenantId, OriginalId = ActivityId, Source = source, Type = "Overnight", DetectionMethod = "Auto",
        StartTime = At, EndTime = At.AddHours(8),
    };

    public static TheoryData<string, bool, bool> DeletedSleep => new()
    {
        { "Manual", false, true }, { "Manual", true, true }, { "Oura", false, false }, { "Oura", true, false },
    };

    [Theory]
    [MemberData(nameof(DeletedSleep))]
    public async Task ADeletedSleepSession_HoldsAnActivityOnlyWhenAnActivityStoredIt_AndHoldsSleepAlways(
        string source, bool purged, bool holdsAnActivity)
    {
        await DeleteSleepAsync(source, purged);

        foreach (var id in new[] { ActivityId, SessionId.ToString() })
        {
            (await _activity.IsDeletedByUserAsync(id)).Should().Be(holdsAnActivity);
            (await _activity.IsSleepDeletedByUserAsync(id)).Should().BeTrue();
        }

        (await _activity.IsSleepDeletedByUserAsync("b0000000000000000000000b")).Should().BeFalse();
    }

    [Theory]
    [InlineData("Manual", false)]
    [InlineData("Garmin", true)]
    public async Task ALiveSessionAnActivityStored_LetsSleepBeSavedOverADeletedRingNight(string live, bool refused)
    {
        await DeleteSleepAsync("Oura", purged: false);
        _context.Add(Session(live, Guid.CreateVersion7()));
        await _context.SaveChangesAsync();

        (await _activity.IsSleepDeletedByUserAsync(ActivityId)).Should().Be(refused);
    }

    [Fact]
    public async Task ASleepSessionTheSystemDeleted_HoldsNoSleep()
    {
        await DeleteSleepAsync("Oura", purged: false, byUser: false);

        (await _activity.IsSleepDeletedByUserAsync(ActivityId)).Should().BeFalse();
    }

    [Fact]
    public async Task ABlockOfAnotherTable_HoldsNothing()
    {
        await BlockAsync(Table<NoteEntity>(), RecreationBlockKind.OriginalId, ActivityId);

        (await WriteAsync(WithId(ActivityId))).HeartRateWrites.Created.Should().ContainSingle();
        (await _activity.IsDeletedByUserAsync(ActivityId)).Should().BeFalse();
    }
}
