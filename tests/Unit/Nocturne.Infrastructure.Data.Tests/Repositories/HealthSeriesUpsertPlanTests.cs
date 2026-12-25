using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// The row a record with a sync key and an id writes, the same for the activity write and for the write of each
/// health series.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class HealthSeriesUpsertPlanTests : IDisposable
{
    private const string Id = "a0000000000000000000000a";
    private const string OtherId = "b0000000000000000000000b";
    private const string Source = "watch";
    private const string Sync = "beat-1";
    private const string OtherSync = "beat-2";
    private const int Stored = 60;

    private static readonly DateTime At = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public HealthSeriesUpsertPlanTests() => _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant);

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    public enum Writer { ActivityHeartRate, ActivityStepCount, HeartRate, StepCount, BodyWeight, FluidIntake }

    public enum State { Live, DeletedByUser, DeletedBySystem }

    public static TheoryData<Writer> Writers => [.. Enum.GetValues<Writer>()];

    private sealed record Sent(string? Id, string? Sync, int Value);

    private static Type EntityOf(Writer writer) => writer switch
    {
        Writer.ActivityHeartRate or Writer.HeartRate => typeof(HeartRateEntity),
        Writer.ActivityStepCount or Writer.StepCount => typeof(StepCountEntity),
        Writer.BodyWeight => typeof(BodyWeightEntity),
        _ => typeof(FluidIntakeEntity),
    };

    /// <summary>The positions the activity write reported as deleted by the user. A series write reports none.</summary>
    private List<int> _refused = [];

    private void ShouldHaveRefused(Writer writer, params int[] positions)
    {
        if (writer is Writer.ActivityHeartRate or Writer.ActivityStepCount)
            _refused.Should().Equal(positions);
    }

    /// <summary>Writes the records as <paramref name="writer"/> does and answers the values it reports as stored.</summary>
    private async Task<List<int>> WriteAsync(Writer writer, params Sent[] records)
    {
        await using var db = _db.CreateContext(_tenant);
        var contexts = new TestNocturneDbContextFactory(db);
        HeartRate Heart(Sent s) => new()
        {
            Id = s.Id,
            Timestamp = At,
            Bpm = s.Value,
            DataSource = s.Sync is null ? null : Source,
            SyncIdentifier = s.Sync,
        };
        StepCount Steps(Sent s) => new()
        {
            Id = s.Id,
            Timestamp = At,
            Metric = s.Value,
            DataSource = s.Sync is null ? null : Source,
            SyncIdentifier = s.Sync,
        };

        switch (writer)
        {
            case Writer.BodyWeight:
                return [.. (await new BodyWeightRepository(contexts, TimeProvider.System).UpsertAsync([.. records.Select(s => new BodyWeight
                {
                    Id = s.Id, Mills = At.ToMills(), WeightKg = s.Value, DataSource = s.Sync is null ? null : Source, SyncIdentifier = s.Sync,
                })])).Select(r => (int)r.WeightKg)];
            case Writer.FluidIntake:
                return [.. (await new FluidIntakeRepository(contexts, TimeProvider.System).UpsertAsync([.. records.Select(s => new FluidIntake
                {
                    Id = s.Id, Timestamp = At, VolumeMl = s.Value, DataSource = s.Sync is null ? null : Source, SyncIdentifier = s.Sync,
                })])).Select(r => (int)r.VolumeMl)];
            case Writer.HeartRate:
                return [.. (await new HeartRateRepository(contexts, TimeProvider.System).UpsertAsync([.. records.Select(Heart)])).Select(r => r.Bpm)];
            case Writer.StepCount:
                return [.. (await new StepCountRepository(contexts, TimeProvider.System).UpsertAsync([.. records.Select(Steps)])).Select(r => r.Metric)];
        }

        var written = await new ActivityRecordRepository(contexts, TimeProvider.System).WriteHealthSeriesAsync(
            writer == Writer.ActivityHeartRate ? [.. records.Select((r, i) => (i, Heart(r)))] : [],
            writer == Writer.ActivityStepCount ? [.. records.Select((r, i) => (i, Steps(r)))] : []);
        _refused = [.. written.HeartRateWrites.DeletedByUser, .. written.StepCountWrites.DeletedByUser];
        return
        [
            .. Values(written.HeartRateWrites, r => r.Bpm),
            .. Values(written.StepCountWrites, r => r.Metric),
        ];
    }

    private static IEnumerable<int> Values<T>(ActivitySeriesWrite<T> write, Func<T, int> value) =>
        write.Created.Concat(write.Updated).Concat(write.Unchanged).OrderBy(r => r.Index).Select(r => value(r.Record));

    private async Task<Guid> StoreAsync(Writer writer, State state, string? originalId = null, string? sync = null, Guid? id = null, string source = Source)
    {
        await using var db = _db.CreateContext(_tenant);
        var key = id ?? Guid.CreateVersion7();
        var storedSource = sync is null ? null : source;
        ISoftDeletable row = writer switch
        {
            Writer.ActivityHeartRate or Writer.HeartRate =>
                new HeartRateEntity { Id = key, TenantId = _tenant, OriginalId = originalId, Timestamp = At, Bpm = Stored, DataSource = storedSource, SyncIdentifier = sync },
            Writer.ActivityStepCount or Writer.StepCount =>
                new StepCountEntity { Id = key, TenantId = _tenant, OriginalId = originalId, Timestamp = At, Metric = Stored, DataSource = storedSource, SyncIdentifier = sync },
            Writer.BodyWeight =>
                new BodyWeightEntity { Id = key, TenantId = _tenant, OriginalId = originalId, Mills = At.ToMills(), WeightKg = Stored, DataSource = storedSource, SyncIdentifier = sync },
            _ => new FluidIntakeEntity { Id = key, TenantId = _tenant, OriginalId = originalId, Timestamp = At, VolumeMl = Stored, DataSource = storedSource, SyncIdentifier = sync },
        };
        db.Add(row);
        if (state != State.Live)
        {
            row.DeletedAt = At;
            db.Entry(row).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = state == State.DeletedByUser;
        }

        await db.SaveChangesAsync();
        return key;
    }

    private async Task BlockAsync(Writer writer, string kind, string key)
    {
        await using var db = _db.CreateContext(_tenant);
        db.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = _tenant,
            RecordTable = db.Model.FindEntityType(EntityOf(writer))!.GetTableName()!,
            KeyKind = kind,
            Key = key,
            DeletedAt = At,
        });
        await db.SaveChangesAsync();
    }

    private async Task<List<(Guid Id, int Value, bool Live)>> RowsAsync(Writer writer)
    {
        await using var db = _db.CreateContext(_tenant);
        return writer switch
        {
            Writer.ActivityHeartRate or Writer.HeartRate =>
                [.. (await db.HeartRates.IncludingDeleted().ToListAsync()).Select(r => (r.Id, r.Bpm, r.DeletedAt is null))],
            Writer.ActivityStepCount or Writer.StepCount =>
                [.. (await db.StepCounts.IncludingDeleted().ToListAsync()).Select(r => (r.Id, r.Metric, r.DeletedAt is null))],
            Writer.BodyWeight =>
                [.. (await db.BodyWeights.IncludingDeleted().ToListAsync()).Select(r => (r.Id, (int)r.WeightKg, r.DeletedAt is null))],
            _ => [.. (await db.FluidIntakes.IncludingDeleted().ToListAsync()).Select(r => (r.Id, (int)r.VolumeMl, r.DeletedAt is null))],
        };
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task KeysOfTwoLiveRows_WriteTheRowOfTheSyncKey(Writer writer)
    {
        var bySync = await StoreAsync(writer, State.Live, sync: Sync);
        var byId = await StoreAsync(writer, State.Live, originalId: Id);

        (await WriteAsync(writer, new Sent(Id, Sync, 90))).Should().Equal(90);

        (await RowsAsync(writer)).Should().BeEquivalentTo([(bySync, 90, true), (byId, Stored, true)]);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task AnIdFindsItsRowByOriginalIdOrByTheKeyItDerives(Writer writer)
    {
        var byOriginalId = await StoreAsync(writer, State.Live, originalId: Id);
        var byKey = await StoreAsync(writer, State.Live, id: RecordIdKey.ParseIdToGuid(OtherId));

        (await WriteAsync(writer, new Sent(Id, Sync, 90), new Sent(OtherId, null, 91))).Should().Equal(90, 91);

        (await RowsAsync(writer)).Should().BeEquivalentTo([(byOriginalId, 90, true), (byKey, 91, true)]);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task ADeletedRecordOfOneKey_RefusesTheWriteThoughTheOtherNamesALiveRow(Writer writer)
    {
        await StoreAsync(writer, State.Live, sync: Sync);
        await StoreAsync(writer, State.DeletedByUser, originalId: Id);
        await StoreAsync(writer, State.DeletedByUser, sync: OtherSync);
        await StoreAsync(writer, State.Live, originalId: OtherId);

        (await WriteAsync(writer, new Sent(Id, Sync, 90), new Sent(OtherId, OtherSync, 91))).Should().BeEmpty();
        ShouldHaveRefused(writer, 0, 1);

        (await RowsAsync(writer)).Should().HaveCount(4).And.OnlyContain(r => r.Value == Stored);
    }

    public static TheoryData<Writer, string, string> Blocks
    {
        get
        {
            var data = new TheoryData<Writer, string, string>();
            foreach (var writer in Enum.GetValues<Writer>())
            {
                data.Add(writer, RecreationBlockKind.SyncKey, $"{Source}|{Sync}");
                data.Add(writer, RecreationBlockKind.OriginalId, Id);
                data.Add(writer, RecreationBlockKind.Id, RecordIdKey.ParseIdToGuid(Id).ToString());
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Blocks))]
    public async Task ABlockOfOneKey_RefusesTheWriteThoughTheOtherNamesALiveRow(Writer writer, string kind, string key)
    {
        await BlockAsync(writer, kind, key);
        if (kind == RecreationBlockKind.SyncKey)
            await StoreAsync(writer, State.Live, originalId: Id);
        else
            await StoreAsync(writer, State.Live, sync: Sync);

        (await WriteAsync(writer, new Sent(Id, Sync, 90))).Should().BeEmpty();
        ShouldHaveRefused(writer, 0);

        (await RowsAsync(writer)).Should().ContainSingle().Which.Value.Should().Be(Stored);
    }

    [Theory]
    [MemberData(nameof(Blocks))]
    public async Task ALiveRowOfAKey_WinsOverABlockAndADeletedRowOfThatKey(Writer writer, string kind, string key)
    {
        await BlockAsync(writer, kind, key);
        var live = kind == RecreationBlockKind.SyncKey
            ? await StoreAsync(writer, State.Live, sync: Sync)
            : await StoreAsync(writer, State.Live, originalId: Id);
        var deleted = kind == RecreationBlockKind.SyncKey
            ? await StoreAsync(writer, State.DeletedByUser, sync: Sync)
            : await StoreAsync(writer, State.DeletedByUser, originalId: Id);

        (await WriteAsync(writer, new Sent(Id, Sync, 90))).Should().Equal(90);

        (await RowsAsync(writer)).Should().BeEquivalentTo([(live, 90, true), (deleted, Stored, false)]);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task ARowTheSystemDeleted_IsRevivedByItsIdAndNotByItsSyncKey(Writer writer)
    {
        var byId = await StoreAsync(writer, State.DeletedBySystem, originalId: Id);
        var bySync = await StoreAsync(writer, State.DeletedBySystem, sync: OtherSync);

        (await WriteAsync(writer, new Sent(Id, Sync, 90), new Sent(null, OtherSync, 91))).Should().Equal(90, 91);

        var rows = await RowsAsync(writer);
        rows.Should().HaveCount(3).And.Contain([(byId, 90, true), (bySync, Stored, false)]);
        rows.Should().ContainSingle(r => r.Id != byId && r.Id != bySync).Which.Should().Match<(Guid, int Value, bool Live)>(r => r.Value == 91 && r.Live);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task ALiveRowOfTheSyncKey_IsWrittenAndARowTheSystemDeletedUnderTheIdStays(Writer writer)
    {
        var bySync = await StoreAsync(writer, State.Live, sync: Sync);
        var byId = await StoreAsync(writer, State.DeletedBySystem, originalId: Id);

        (await WriteAsync(writer, new Sent(Id, Sync, 90))).Should().Equal(90);

        (await RowsAsync(writer)).Should().BeEquivalentTo([(bySync, 90, true), (byId, Stored, false)]);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task ALiveRowWithTheSyncKeyOfTheDeletedRow_IsWrittenAndTheDeletedRowStays(Writer writer)
    {
        var deleted = await StoreAsync(writer, State.DeletedBySystem, originalId: Id, sync: Sync);
        var live = await StoreAsync(writer, State.Live, sync: Sync);

        (await WriteAsync(writer, new Sent(Id, null, 90))).Should().Equal(90);
        (await WriteAsync(writer, new Sent(Id, OtherSync, 91))).Should().Equal(91);

        (await RowsAsync(writer)).Should().BeEquivalentTo([(live, 91, true), (deleted, Stored, false)]);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task ARecordThatRevivesARow_SharesTheSyncKeyOfThatRowWithTheBatch(Writer writer)
    {
        var deleted = await StoreAsync(writer, State.DeletedBySystem, originalId: Id, sync: Sync);
        var other = await StoreAsync(writer, State.DeletedBySystem, originalId: OtherId, sync: OtherSync);

        (await WriteAsync(
            writer,
            new Sent(Id, null, 80), new Sent(null, Sync, 81),
            new Sent(null, OtherSync, 82), new Sent(OtherId, null, 83))).Should().Equal(81, 83);

        var rows = await RowsAsync(writer);
        rows.Should().HaveCount(3).And.Contain([(deleted, Stored, false), (other, 83, true)]);
        rows.Should().ContainSingle(r => r.Value == 81 && r.Live);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task TwoDeletedRowsOfOneSyncKey_AreNotBothRevived(Writer writer)
    {
        var first = await StoreAsync(writer, State.DeletedBySystem, originalId: Id, sync: Sync);
        var last = await StoreAsync(writer, State.DeletedBySystem, originalId: OtherId, sync: Sync);

        (await WriteAsync(writer, new Sent(Id, null, 80), new Sent(OtherId, null, 81))).Should().Equal(81);

        (await RowsAsync(writer)).Should().BeEquivalentTo([(first, Stored, false), (last, 81, true)]);
    }

    /// <summary>A row stored under an import's label takes the key of the uploader that sends it, and so gives up its own.</summary>
    [Fact]
    public async Task ARevivedRowThatTheUploadClaims_IsRevivedBesideALiveRowWithTheKeyItGivesUp()
    {
        var deleted = await StoreAsync(Writer.HeartRate, State.DeletedBySystem, originalId: Id, sync: Sync, source: DataSources.NightscoutApiImport);
        var live = await StoreAsync(Writer.HeartRate, State.Live, sync: Sync, source: DataSources.NightscoutApiImport);

        (await WriteAsync(Writer.HeartRate, new Sent(Id, Sync, 90))).Should().Equal(90);

        (await RowsAsync(Writer.HeartRate)).Should().BeEquivalentTo([(deleted, 90, true), (live, Stored, true)]);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task ABatchThatRepeatsAKey_KeepsItsLastRecord(Writer writer)
    {
        (await WriteAsync(
            writer,
            new Sent(Id, null, 80), new Sent(Id, Sync, 81),
            new Sent(OtherId, OtherSync, 82), new Sent(null, OtherSync, 83))).Should().Equal(81, 83);

        (await RowsAsync(writer)).Select(r => r.Value).Should().BeEquivalentTo([81, 83]);
    }

    /// <summary>The middle record shares a key with each of the others, and gives way to the last.</summary>
    [Theory]
    [MemberData(nameof(Writers))]
    public async Task ARecordThatGivesWay_TakesNothingFromTheOnesBeforeIt(Writer writer)
    {
        (await WriteAsync(
            writer, new Sent(Id, null, 80), new Sent(Id, Sync, 81), new Sent(OtherId, Sync, 82))).Should().Equal(80, 82);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task ARefusedRecord_TakesNothingFromTheOnesBeforeIt(Writer writer)
    {
        await StoreAsync(writer, State.DeletedByUser, originalId: Id);

        (await WriteAsync(writer, new Sent(OtherId, Sync, 80), new Sent(Id, Sync, 81))).Should().Equal(80);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task TwoRecordsThatNameOneRowByDifferentKeys_LeaveTheLast(Writer writer)
    {
        var row = await StoreAsync(writer, State.Live, originalId: Id, sync: Sync);

        (await WriteAsync(writer, new Sent(Id, null, 80), new Sent(null, Sync, 81))).Should().Equal(81);

        (await RowsAsync(writer)).Should().Equal((row, 81, true));
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task RecordsWithNoKey_AreEachStored(Writer writer)
    {
        await WriteAsync(writer, new Sent(null, null, 80), new Sent("", null, 81));

        (await WriteAsync(writer, new Sent(null, null, 80))).Should().Equal(80);
        (await RowsAsync(writer)).Should().HaveCount(3);
    }
}
