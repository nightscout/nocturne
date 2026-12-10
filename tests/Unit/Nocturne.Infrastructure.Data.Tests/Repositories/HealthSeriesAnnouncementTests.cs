using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// Each write over a heart rate, step count or body weight series announces the series' record type
/// once its change is committed, and one that changes no row announces nothing.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class HealthSeriesAnnouncementTests : IDisposable
{
    private const string Source = "health-source";
    private const string OtherSource = "other-source";

    private static readonly DateTime At = new(2026, 9, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public HealthSeriesAnnouncementTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant, "a");
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    public static TheoryData<string> Names => new() { nameof(HeartRate), nameof(StepCount), nameof(BodyWeight) };

    private static class Records
    {
        public static HeartRate HeartRate(int value, string source, string key) => new()
        {
            Timestamp = At.AddMinutes(KeyOffset(key)),
            Bpm = 60 + value,
            DataSource = source,
            SyncIdentifier = key,
        };

        public static StepCount StepCount(int value, string source, string key) => new()
        {
            Timestamp = At.AddMinutes(KeyOffset(key)),
            Metric = value,
            DataSource = source,
            SyncIdentifier = key,
        };

        public static BodyWeight BodyWeight(int value, string source, string key) => new()
        {
            Mills = new DateTimeOffset(At.AddMinutes(KeyOffset(key))).ToUnixTimeMilliseconds(),
            WeightKg = 70 + value,
            DataSource = source,
            SyncIdentifier = key,
        };

        private static int KeyOffset(string key) => int.Parse(key[1..]) * 10;
    }

    /// <summary>One series as the tests drive it, whatever its record type.</summary>
    private sealed class Driver<TModel>(
        Type recordType,
        IHealthSeriesRepository<TModel> repository,
        Func<int, string, string, TModel> record,
        Func<TModel, string> idOf)
        : IDriver where TModel : class
    {
        public Type RecordType => recordType;

        public async Task<string> UpsertAsync(int value, string source, string key) =>
            idOf((await repository.UpsertAsync([record(value, source, key)])).Single());

        public async Task<int> UpsertManyAsync(params (int Value, string Source, string Key)[] rows) =>
            (await repository.UpsertAsync([.. rows.Select(row => record(row.Value, row.Source, row.Key))])).Count;

        public async Task<bool> UpdateAsync(string id, int value, string source, string key) =>
            await repository.UpdateAsync(id, record(value, source, key)) is not null;

        public Task<bool> DeleteAsync(string id) => repository.DeleteAsync(id);

        public Task<int> PurgeAsync(string source) => repository.PurgeSourceAsync(source);

        public Task<int> RetireAsync(string source, string id) =>
            repository.RetireAsync(source, [Guid.Parse(id)], At.AddDays(1));
    }

    private interface IDriver
    {
        Type RecordType { get; }

        Task<string> UpsertAsync(int value, string source, string key);

        Task<int> UpsertManyAsync(params (int Value, string Source, string Key)[] rows);

        Task<bool> UpdateAsync(string id, int value, string source, string key);

        Task<bool> DeleteAsync(string id);

        Task<int> PurgeAsync(string source);

        Task<int> RetireAsync(string source, string id);
    }

    private IDriver DriverFor(string name, IRecordChangePublisher? changes)
    {
        var factory = _db.ContextFactory.AsNocturneFactory();
        return name switch
        {
            nameof(HeartRate) => new Driver<HeartRate>(
                typeof(HeartRate), new HeartRateRepository(factory, TimeProvider.System, changes), Records.HeartRate, r => r.Id!),
            nameof(StepCount) => new Driver<StepCount>(
                typeof(StepCount), new StepCountRepository(factory, TimeProvider.System, changes), Records.StepCount, r => r.Id!),
            nameof(BodyWeight) => new Driver<BodyWeight>(
                typeof(BodyWeight), new BodyWeightRepository(factory, TimeProvider.System, changes), Records.BodyWeight, r => r.Id!),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };
    }

    private async Task<int> LiveRowsAsync(string name)
    {
        await using var db = _db.CreateContext(_tenant);
        return name switch
        {
            nameof(HeartRate) => await db.HeartRates.CountAsync(),
            nameof(StepCount) => await db.StepCounts.CountAsync(),
            _ => await db.BodyWeights.CountAsync(),
        };
    }

    private ReadAtPublishRecordChanges<int> Announced(string name) => new(() => LiveRowsAsync(name));

    private async Task<string> SeedAsync(string name, string source = Source, string key = "k1") =>
        await DriverFor(name, changes: null).UpsertAsync(1, source, key);

    [Theory]
    [MemberData(nameof(Names))]
    public async Task AnUpsertThatInsertsARowAnnouncesOnceItIsCommitted(string name)
    {
        var changes = Announced(name);
        var driver = DriverFor(name, changes);

        await driver.UpsertAsync(1, Source, "k1");

        changes.ReadsAtEachPublishOf(driver.RecordType).Should().Equal(1);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task AnUpsertThatChangesAStoredRowAnnouncesOnceItIsCommitted(string name)
    {
        await SeedAsync(name);
        var changes = Announced(name);
        var driver = DriverFor(name, changes);

        await driver.UpsertAsync(2, Source, "k1");

        changes.ReadsAtEachPublishOf(driver.RecordType).Should().Equal(1);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task AnUpsertOfABatchAnnouncesOnce(string name)
    {
        var changes = Announced(name);
        var driver = DriverFor(name, changes);

        await driver.UpsertManyAsync((1, Source, "k1"), (2, Source, "k2"));

        changes.ReadsAtEachPublishOf(driver.RecordType).Should().Equal(2);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task AnUpsertThatChangesNoRowAnnouncesNothing(string name)
    {
        await SeedAsync(name);
        var changes = Announced(name);
        var driver = DriverFor(name, changes);

        await driver.UpsertManyAsync();
        await driver.UpsertAsync(1, Source, "k1");

        changes.Published.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task AnUpdateAnnouncesOnceItIsCommittedAndOnlyWhenItFoundTheRow(string name)
    {
        var id = await SeedAsync(name);
        var changes = Announced(name);
        var driver = DriverFor(name, changes);

        (await driver.UpdateAsync(Guid.CreateVersion7().ToString(), 3, Source, "k1")).Should().BeFalse();
        changes.Published.Should().BeEmpty();

        (await driver.UpdateAsync(id, 3, Source, "k1")).Should().BeTrue();
        changes.ReadsAtEachPublishOf(driver.RecordType).Should().Equal(1);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task AnUpdateThatChangesNothingAnnouncesNothing(string name)
    {
        var id = await SeedAsync(name);
        var changes = Announced(name);
        var driver = DriverFor(name, changes);

        await driver.UpdateAsync(id, 1, Source, "k1");

        changes.Published.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task ADeleteAnnouncesOnceItIsCommittedAndOnlyWhenItFoundTheRow(string name)
    {
        var id = await SeedAsync(name);
        var changes = Announced(name);
        var driver = DriverFor(name, changes);

        (await driver.DeleteAsync(Guid.CreateVersion7().ToString())).Should().BeFalse();
        changes.Published.Should().BeEmpty();

        (await driver.DeleteAsync(id)).Should().BeTrue();
        changes.ReadsAtEachPublishOf(driver.RecordType).Should().Equal(0);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task APurgeAnnouncesOnceItIsCommittedAndOnlyWhenItMatchedARow(string name)
    {
        await SeedAsync(name);
        var changes = Announced(name);
        var driver = DriverFor(name, changes);

        (await driver.PurgeAsync(OtherSource)).Should().Be(0);
        changes.Published.Should().BeEmpty();

        (await driver.PurgeAsync(Source)).Should().Be(1);
        changes.ReadsAtEachPublishOf(driver.RecordType).Should().Equal(0);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task ARetireAnnouncesOnceItIsCommittedAndOnlyWhenItMatchedARow(string name)
    {
        var id = await SeedAsync(name);
        var changes = Announced(name);
        var driver = DriverFor(name, changes);

        (await driver.RetireAsync(OtherSource, id)).Should().Be(0);
        changes.Published.Should().BeEmpty();

        (await driver.RetireAsync(Source, id)).Should().Be(1);
        changes.ReadsAtEachPublishOf(driver.RecordType).Should().Equal(0);
    }

    [Fact]
    public async Task AUnitAnnouncesEachSeriesItWroteOnceItHasCommitted()
    {
        var changes = new ReadAtPublishRecordChanges<int>(async () =>
            await LiveRowsAsync(nameof(HeartRate)) + await LiveRowsAsync(nameof(StepCount)) + await LiveRowsAsync(nameof(BodyWeight)));
        var transactions = new HealthRecordTransactions(_db.ContextFactory.AsNocturneFactory(), TimeProvider.System, changes);

        await transactions.CommitAsync(async (repositories, ct) =>
        {
            await repositories.HeartRateRecords.UpsertAsync([Records.HeartRate(1, Source, "k1")], ct);
            await repositories.StepCountRecords.UpsertAsync([Records.StepCount(1, Source, "k1")], ct);
            await repositories.BodyWeightRecords.UpsertAsync([Records.BodyWeight(1, Source, "k1")], ct);
        });

        var published = changes.Published.Should().ContainSingle().Subject;
        published.Types.Should().BeEquivalentTo([typeof(HeartRate), typeof(StepCount), typeof(BodyWeight)]);
        published.Read.Should().Be(3, "the rows are committed before they are announced");
    }

    [Fact]
    public async Task AUnitWhoseWorkFailsAnnouncesNothing()
    {
        var changes = new RecordingRecordChanges();
        var transactions = new HealthRecordTransactions(_db.ContextFactory.AsNocturneFactory(), TimeProvider.System, changes);

        var commit = () => transactions.CommitAsync(async (repositories, ct) =>
        {
            await repositories.HeartRateRecords.UpsertAsync([Records.HeartRate(1, Source, "k1")], ct);
            throw new InvalidOperationException("refused");
        });

        await commit.Should().ThrowAsync<InvalidOperationException>();
        changes.Batches.Should().BeEmpty();
        (await LiveRowsAsync(nameof(HeartRate))).Should().Be(0);
    }

    [Fact]
    public async Task AUnitThatChangesNoRowAnnouncesNothing()
    {
        var changes = new RecordingRecordChanges();
        var transactions = new HealthRecordTransactions(_db.ContextFactory.AsNocturneFactory(), TimeProvider.System, changes);

        await transactions.CommitAsync((repositories, ct) => repositories.HeartRateRecords.UpsertAsync([], ct));

        changes.Batches.Should().BeEmpty();
    }
}
