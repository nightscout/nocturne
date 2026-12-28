using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A history-clamped writer's parts take the sync keys the rows the clamp hides hold, as an unclamped writer's
/// take the stored ones, and the batch answers each such part with the key the upload sent. The clamp is stood in
/// by group rows that name a row the database does not hold.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerHiddenKeyTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Group = Guid.Parse("01900000-0000-7000-8000-000000000001");
    private const long At = 1_780_000_000_000;
    private const string Id = "x-1";
    private const string Sender = "loop";
    private const string StoredSource = "aaps";
    private const string StoredSync = "s-1";
    private const string OtherSource = "xdrip";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly GroupRows _keys;
    private readonly TreatmentDecomposer _decomposer;
    private readonly Func<TimeProvider, TreatmentDecomposer> _decomposerAt;
    private readonly ICarbIntakeRepository _carbs;
    private readonly Mock<IStateSpanService> _refusingSpans = new();
    private readonly TreatmentDecomposer _overRefusingSpans;

    public TreatmentDecomposerHiddenKeyTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        var factory = new TestNocturneDbContextFactory(_context);
        var audit = new AuditContext { IsSystem = true };
        var dedup = Mock.Of<IDuplicateLinker>();
        _keys = new GroupRows(new DecomposedTreatmentKeys(factory, TimeProvider.System));
        _carbs = HiddenGroupCarbs.Over(
            new CarbIntakeRepository(factory, dedup, audit, NullLogger<CarbIntakeRepository>.Instance));
        _decomposerAt = time => TreatmentDecomposerDoubles.Stored(
            factory, dedup, audit,
            stateSpans: new StateSpanService(
                new StateSpanRepository(factory, dedup, audit, NullLogger<StateSpanRepository>.Instance),
                NullLogger<StateSpanService>.Instance),
            keys: _keys, time: time, carbIntakes: _carbs);
        _refusingSpans.BacksWith([]);
        _overRefusingSpans = TreatmentDecomposerDoubles.Stored(factory, dedup, audit, stateSpans: _refusingSpans.Object);
        _decomposer = _decomposerAt(TimeProvider.System);
    }

    /// <summary>A decomposer whose history window starts <paramref name="later"/> after <see cref="At"/>.</summary>
    private TreatmentDecomposer WithWindowStarting(TimeSpan later) =>
        _decomposerAt(new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(At) + HistoryClamp.Window + later));

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>An exercise that carries insulin and carbs: a span, a bolus and a carb intake, so a stored bolus leaves nothing to drop.</summary>
    private static Treatment Exercise() => new()
    {
        Id = Id,
        EventType = "Exercise",
        Mills = At,
        Duration = 30,
        Insulin = 2,
        Carbs = 20,
        DataSource = Sender,
    };

    private static StoredGroupRow StoredBolus => new(typeof(V4Models.Bolus), Id, Group, StoredSource, StoredSync);

    private async Task StoreBolusAsync(string source = StoredSource, string? sync = StoredSync)
    {
        _context.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = Id,
            CorrelationId = Group,
            DataSource = source,
            SyncIdentifier = sync,
            Insulin = 2,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private async Task StoreSpanAsync(string source = StoredSource)
    {
        _context.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = Id,
            Category = StateSpanCategory.Exercise.ToString(),
            State = "Active",
            Source = source,
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime.AddMinutes(30),
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private async Task StoreCarbsAsync(string source, string sync, string legacyId = Id, double carbs = 20)
    {
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyId,
            CorrelationId = Group,
            DataSource = source,
            SyncIdentifier = sync,
            Carbs = carbs,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    private async Task<(string? Source, string? Sync)> StoredCarbsAsync()
    {
        _context.ChangeTracker.Clear();
        var carbs = await _context.CarbIntakes.AsNoTracking().SingleAsync(c => c.LegacyId == Id);
        return (carbs.DataSource, carbs.SyncIdentifier);
    }

    private async Task<string?> StoredSpanSourceAsync() =>
        (await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == Id)).Source;

    private static (string? Source, string? Sync) Answered<TRecord>(TreatmentDecomposition result)
        where TRecord : V4Models.IV4Record
    {
        var record = result.StoredRecords.OfType<TRecord>().Single();
        return (record.DataSource, (record as V4Models.ISyncIdentified)?.SyncIdentifier);
    }

    private static string? AnsweredSpanSource(TreatmentDecomposition result) =>
        result.StoredRecords.OfType<StateSpan>().Single(s => s.OriginalId == Id).Source;

    [Fact]
    public async Task AnUploadThatAddsPartsBesideAHiddenBolus_StoresThemUnderItsKeyAndAnswersTheUploads()
    {
        _keys.Rows = [StoredBolus];

        var result = await _decomposer.DecomposeBatchAsync([Exercise()], WriteOrigin.Live);

        result.ThrowIfRejected(0);
        (await StoredCarbsAsync()).Should().Be((StoredSource, StoredSync));
        (await StoredSpanSourceAsync()).Should().Be(StoredSource);
        Answered<V4Models.CarbIntake>(result).Should().Be((Sender, (string?)null), "the hidden bolus's key is not the writer's to read");
        AnsweredSpanSource(result).Should().Be(Sender);
        Answered<V4Models.Bolus>(result).Should().Be((Sender, (string?)null), "an upload leaves a stored part's key to its upsert");
    }

    /// <summary>The span runs 30 minutes from the treatment's time.</summary>
    [Theory]
    [InlineData(10, Sender)]
    [InlineData(30, Sender)]
    [InlineData(31, StoredSource)]
    public async Task ASpanAddedBesideAHiddenBolus_TakesItsSourceOnlyWhenItEndsBeforeTheWindow(int startsAfterMinutes, string expected)
    {
        _keys.Rows = [StoredBolus];

        var result = await WithWindowStarting(TimeSpan.FromMinutes(startsAfterMinutes)).DecomposeBatchAsync([Exercise()], WriteOrigin.Live);

        result.ThrowIfRejected(0);
        (await StoredSpanSourceAsync()).Should().Be(expected);
        (await StoredCarbsAsync()).Should().Be((StoredSource, StoredSync), "the carbs lie before the window");
        AnsweredSpanSource(result).Should().Be(Sender);
    }

    [Fact]
    public async Task ASpanWithNoEndAddedBesideAHiddenBolus_TakesTheUploadsSource()
    {
        _keys.Rows = [StoredBolus];
        var open = Exercise();
        (open.EventType, open.Duration) = ("Temporary Override", null);

        (await _decomposer.DecomposeBatchAsync([open], WriteOrigin.Live)).ThrowIfRejected(0);

        var span = await _context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == Id);
        span.EndTimestamp.Should().BeNull();
        span.Source.Should().Be(Sender);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteThatMovesAHiddenBolusIntoTheWindow_IsRefusedWhole(bool edit)
    {
        _keys.Rows = [StoredBolus];
        var decomposer = WithWindowStarting(TimeSpan.Zero);

        var result = edit
            ? await decomposer.EditBatchAsync([Exercise()], WriteOrigin.Live)
            : await decomposer.DecomposeBatchAsync([Exercise()], WriteOrigin.Live);

        result.Rejected.Should().ContainKey(0).WhoseValue.Should().BeOfType<HistoryClampRefusalException>();
        result.StoredRecords.Should().BeEmpty();
        (await _context.CarbIntakes.CountAsync()).Should().Be(0);
        (await _context.StateSpans.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AWriteThatMovesAHiddenBolusIntoTheWindow_IsRefusedBesideAHiddenRowItLeaves()
    {
        _keys.Rows = [StoredBolus, new(typeof(V4Models.ProfileActivation), Id, Group, StoredSource, StoredSync)];

        var result = await WithWindowStarting(TimeSpan.Zero).DecomposeBatchAsync([Exercise()], WriteOrigin.Live);

        result.Rejected.Should().ContainKey(0).WhoseValue.Should().BeOfType<HistoryClampRefusalException>();
    }

    /// <summary>
    /// The clamp shows the bolus and hides the carbs its meal keyed apart, which an upload's carbs would be written onto.
    /// Carbs the clamp shows under the treatment's own id take the write instead.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteBesideHiddenMealCarbsKeyedApart_IsRefusedUnlessItsOwnCarbsAreShown(bool ownCarbs)
    {
        await StoreBolusAsync();
        await StoreCarbsAsync(OtherSource, "s-2", "x-1-carbs", carbs: 40);
        if (ownCarbs)
            await StoreCarbsAsync(StoredSource, StoredSync);
        _keys.Rows = [StoredBolus];

        var result = await WithWindowStarting(TimeSpan.Zero).DecomposeBatchAsync([Exercise()], WriteOrigin.Live);

        result.Rejected.ContainsKey(0).Should().Be(!ownCarbs);
    }

    /// <summary>
    /// A suspension the clamp refuses stays as stored, and its treatment is stored. A refusal of another span, or of a
    /// suspension for another reason, refuses the treatment.
    /// </summary>
    [Theory]
    [InlineData("Pump Suspend", true, false)]
    [InlineData("Pump Suspend", false, true)]
    [InlineData("Exercise", true, true)]
    public async Task ARefusedSpan_RefusesItsTreatment_UnlessTheClampHidesASuspension(string eventType, bool byClamp, bool refused)
    {
        DbUpdateException refusal = byClamp
            ? new HistoryClampRefusalException()
            : new DbUpdateException("refused", new Npgsql.PostgresException("too long", "ERROR", "ERROR", "22001"));
        _refusingSpans
            .Setup(s => s.UpsertStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(refusal);
        var upload = new Treatment { Id = Id, EventType = eventType, Mills = At, Duration = 30, DataSource = Sender };

        var result = await _overRefusingSpans.DecomposeBatchAsync([upload], WriteOrigin.Live);

        _refusingSpans.Verify(
            s => s.UpsertStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);
        result.Rejected.ContainsKey(0).Should().Be(refused);
    }

    /// <summary>The bolus half of a split is refused, so the carbs half named by it is too, in either order.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHalfOfAMealWhoseOtherHalfWouldMoveIntoTheWindow_IsRefusedToo(bool halfMoves)
    {
        const string halfId = "x-1-half";
        _keys.Rows = [StoredBolus with { LegacyId = halfMoves ? halfId : Id }];
        var half = Exercise();
        (half.Id, half.PreBolusMealId) = (halfId, Id);
        var other = Exercise();
        other.Id = "x-2";

        var result = await WithWindowStarting(TimeSpan.Zero).DecomposeBatchAsync([Exercise(), half, other], WriteOrigin.Live);

        result.Rejected.Keys.Should().BeEquivalentTo([0, 1]);
        result.Rejected.Values.Should().AllBeOfType<HistoryClampRefusalException>();
        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().Select(c => c.LegacyId).ToListAsync()).Should().Equal("x-2");
    }

    [Fact]
    public async Task AWriteInsideTheWindowOfABolusTheClampShows_IsStored()
    {
        await StoreBolusAsync();
        _keys.Rows = [StoredBolus];

        (await WithWindowStarting(TimeSpan.Zero).DecomposeBatchAsync([Exercise()], WriteOrigin.Live)).ThrowIfRejected(0);

        (await StoredCarbsAsync()).Should().Be((StoredSource, StoredSync));
        (await StoredSpanSourceAsync()).Should().Be(StoredSource);
    }

    [Fact]
    public async Task AnEditOfATreatmentWhoseBolusIsHidden_KeepsTheBolusKeyAndAnswersTheUploads()
    {
        _keys.Rows = [StoredBolus];

        var result = await _decomposer.EditBatchAsync([Exercise()], WriteOrigin.Live);

        result.ThrowIfRejected(0);
        _context.ChangeTracker.Clear();
        var bolus = await _context.Boluses.AsNoTracking().SingleAsync(b => b.LegacyId == Id);
        (bolus.DataSource, bolus.SyncIdentifier).Should().Be((StoredSource, StoredSync), "an edit keeps a stored part's key");
        (await StoredCarbsAsync()).Should().Be((StoredSource, StoredSync));
        Answered<V4Models.Bolus>(result).Should().Be((Sender, (string?)null));
        Answered<V4Models.CarbIntake>(result).Should().Be((Sender, (string?)null));
    }

    [Fact]
    public async Task AnUploadThatAddsPartsBesideABolusTheClampShows_AnswersTheStoredKey()
    {
        await StoreBolusAsync();
        _keys.Rows = [StoredBolus];

        var result = await _decomposer.DecomposeBatchAsync([Exercise()], WriteOrigin.Live);

        result.ThrowIfRejected(0);
        (await StoredCarbsAsync()).Should().Be((StoredSource, StoredSync));
        Answered<V4Models.CarbIntake>(result).Should().Be((StoredSource, StoredSync), "the writer reads the bolus it shares the key with");
        AnsweredSpanSource(result).Should().Be(StoredSource);
    }

    [Fact]
    public async Task AnUploadBesideAHiddenBolusAndASpanTheClampShows_AnswersTheSpanAsStored()
    {
        await StoreSpanAsync();
        _keys.Rows = [StoredBolus];

        var result = await _decomposer.DecomposeBatchAsync([Exercise()], WriteOrigin.Live);

        result.ThrowIfRejected(0);
        (await StoredSpanSourceAsync()).Should().Be(StoredSource);
        AnsweredSpanSource(result).Should().Be(StoredSource, "the writer reads the span that holds the source");
        Answered<V4Models.CarbIntake>(result).Should().Be((Sender, (string?)null), "no row the writer reads holds the bolus's sync identifier");
    }

    [Fact]
    public async Task AWriterTheClampDoesNotLimit_IsAnsweredTheStoredKey()
    {
        await StoreBolusAsync();

        var result = await _decomposer.DecomposeBatchAsync([Exercise()], WriteOrigin.Live);

        result.ThrowIfRejected(0);
        Answered<V4Models.CarbIntake>(result).Should().Be((StoredSource, StoredSync));
    }

    [Fact]
    public async Task AnEditBesideAHiddenBolusAndCarbsTheClampShowsUnderAnotherKey_AnswersOnlyTheHiddenKeysAsSent()
    {
        await StoreCarbsAsync(OtherSource, "s-2");
        _keys.Rows = [StoredBolus, new(typeof(V4Models.CarbIntake), Id, Group, OtherSource, "s-2")];

        var result = await _decomposer.EditBatchAsync([Exercise()], WriteOrigin.Live);

        result.ThrowIfRejected(0);
        (await StoredCarbsAsync()).Should().Be((OtherSource, "s-2"));
        (await StoredSpanSourceAsync()).Should().Be(StoredSource);
        Answered<V4Models.Bolus>(result).Should().Be((Sender, (string?)null), "the carbs the writer reads hold another key");
        AnsweredSpanSource(result).Should().Be(Sender, "the carbs the writer reads hold another source");
        Answered<V4Models.CarbIntake>(result).Should().Be((OtherSource, "s-2"));
    }

    [Fact]
    public async Task AnUploadBesideAHiddenBolusAndASpanTheClampShowsUnderAnotherSource_AnswersTheSpanAsStored()
    {
        await StoreSpanAsync(OtherSource);
        _keys.Rows = [StoredBolus];

        var result = await _decomposer.DecomposeBatchAsync([Exercise()], WriteOrigin.Live);

        result.ThrowIfRejected(0);
        (await StoredSpanSourceAsync()).Should().Be(OtherSource);
        AnsweredSpanSource(result).Should().Be(OtherSource, "the span the writer reads keeps the source it holds");
    }

    /// <summary>
    /// A split's new half under an edit takes the key of the meal it names (<see cref="Treatment.PreBolusMealId"/>).
    /// An exercise stands in for both halves, so the clamped batch has nothing to drop, and the bolus keeps no sync
    /// identifier, so the halves' parts are not matched as one record.
    /// </summary>
    [Fact]
    public async Task AnEditThatAddsAHalfToATreatmentTheClampShows_AnswersTheHalfWithTheTreatmentsSource()
    {
        await StoreBolusAsync(sync: null);
        _keys.Rows = [new(typeof(V4Models.Bolus), Id, Group, StoredSource, null)];
        const string halfId = "x-1-half";
        var half = Exercise();
        half.Id = halfId;
        half.PreBolusMealId = Id;

        var result = await _decomposer.EditBatchAsync([Exercise(), half], WriteOrigin.Live);

        result.ThrowIfRejected(0);
        result.ThrowIfRejected(1);
        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().SingleAsync(c => c.LegacyId == halfId)).DataSource.Should().Be(StoredSource);
        result.StoredRecords.OfType<V4Models.CarbIntake>().Single(c => c.LegacyId == halfId).DataSource.Should().Be(
            StoredSource, "the writer reads the bolus the half's source is read from");
        result.StoredRecords.OfType<StateSpan>().Single(s => s.OriginalId == halfId).Source.Should().Be(StoredSource);
    }

    [Fact]
    public async Task AnUploadThatAddsAHalfToATreatmentTheClampShows_KeepsTheUploadsSourceOnTheHalf()
    {
        await StoreBolusAsync(sync: null);
        _keys.Rows = [new(typeof(V4Models.Bolus), Id, Group, StoredSource, null)];
        const string halfId = "x-1-half";
        var half = Exercise();
        half.Id = halfId;
        half.PreBolusMealId = Id;

        var result = await _decomposer.DecomposeBatchAsync([Exercise(), half], WriteOrigin.Live);

        result.ThrowIfRejected(1);
        _context.ChangeTracker.Clear();
        (await _context.CarbIntakes.AsNoTracking().SingleAsync(c => c.LegacyId == halfId)).DataSource.Should().Be(
            Sender, "an upload's half takes no key from the meal it names");
    }

    /// <summary>
    /// Pins only <see cref="TreatmentDecomposer"/>'s answer comparison: a record answered with a key other than the
    /// hidden one it was written with is left as stored. Postgres cannot hold this state (one live bolus per legacy id),
    /// so the group rows name a hidden bolus the database does not hold beside the one it does.
    /// </summary>
    [Fact]
    public async Task ARecordAnsweredWithAKeyOtherThanTheHiddenOneItWasWrittenWith_IsAnsweredAsStored()
    {
        await StoreBolusAsync(OtherSource, "s-2");
        _keys.Rows = [StoredBolus, new(typeof(V4Models.Bolus), Id, Group, OtherSource, "s-2")];

        var result = await _decomposer.EditBatchAsync([Exercise()], WriteOrigin.Live);

        result.ThrowIfRejected(0);
        _context.ChangeTracker.Clear();
        var bolus = await _context.Boluses.AsNoTracking().SingleAsync(b => b.LegacyId == Id);
        (bolus.DataSource, bolus.SyncIdentifier).Should().Be((OtherSource, "s-2"), "an edit keeps the key of the row it updates");
        Answered<V4Models.Bolus>(result).Should().Be((OtherSource, (string?)"s-2"), "the writer reads the bolus it updated");
        (await StoredCarbsAsync()).Should().Be((StoredSource, StoredSync));
        Answered<V4Models.CarbIntake>(result).Should().Be((Sender, (string?)null));
    }

    /// <summary>The real carb store, which answers every carb intake of a group keyed apart from <see cref="Id"/> as hidden.</summary>
    public class HiddenGroupCarbs : DispatchProxy
    {
        private ICarbIntakeRepository _inner = null!;

        public static ICarbIntakeRepository Over(ICarbIntakeRepository inner)
        {
            var proxy = Create<ICarbIntakeRepository, HiddenGroupCarbs>();
            ((HiddenGroupCarbs)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var answer = targetMethod!.Invoke(_inner, args);
            return targetMethod.Name == nameof(ICarbIntakeRepository.GetGroupCarbsAsync)
                ? HideKeyedApart((Task<IEnumerable<StoredCarbIntake>>)answer!)
                : answer;
        }

        private static async Task<IEnumerable<StoredCarbIntake>> HideKeyedApart(Task<IEnumerable<StoredCarbIntake>> read) =>
            [.. (await read).Select(c => c with { Hidden = c.Record.LegacyId != Id })];
    }

    /// <summary>The real keys, with the group rows a history-clamped writer's lifted read would return set by the test.</summary>
    private sealed class GroupRows(IDecomposedTreatmentKeys keys) : DelegatingDecomposedTreatmentKeys(keys)
    {
        public IReadOnlyList<StoredGroupRow>? Rows { get; set; }

        public override Task<IReadOnlyList<StoredGroupRow>?> GetStoredGroupRowsAsync(
            IReadOnlyCollection<string> legacyIds, CancellationToken ct = default) => Task.FromResult(Rows);
    }
}
