using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// Pump Suspend and Pump Resume treatments through the treatment fold and the real store, whose clock
/// stamps when each event and span arrived (<see cref="PumpModeSpanClock"/>). With a suspension dated a
/// day ahead, in either order, the real suspension runs from its suspend to its resume and the ahead one
/// ends at its own start.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerPumpSuspensionStoreTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Ahead = Now.AddDays(1);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly AuditContext _audit = new();
    private readonly StatementRecorder _statements = new();
    private readonly IDuplicateLinker _dedup = Mock.Of<IDuplicateLinker>();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Now));
    private readonly Mock<ILogger<TreatmentDecomposer>> _logger = new();
    private readonly StateSpanRepository _spans;
    private readonly List<(string Name, object?[]? Args)> _eventCalls = [];
    private readonly TreatmentDecomposer _decomposer;

    public TreatmentDecomposerPumpSuspensionStoreTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", new MutationAuditInterceptor(), _statements).WithClock(_clock);
        _context = _db.CreateContext();
        _factory = new TestNocturneDbContextFactory(_context);
        _spans = new StateSpanRepository(_factory, _dedup, _audit, NullLogger<StateSpanRepository>.Instance);
        _decomposer = TreatmentDecomposerDoubles.Stored(
            _factory, _dedup, _audit,
            stateSpans: new StateSpanService(_spans, NullLogger<StateSpanService>.Instance),
            time: _clock,
            logger: _logger.Object,
            deviceEvents: DeviceStatusDecomposerPumpModeClockTests.RecordingCalls<IDeviceEventRepository>.Over(
                new DeviceEventRepository(_factory, _dedup, _audit, NullLogger<DeviceEventRepository>.Instance), _eventCalls));
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task TheAheadSuspensionFirst_ThenARealSuspensionAndItsResume()
    {
        await DecomposeAsync(PumpEvent("ahead", "Pump Suspend", Ahead));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(1)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:ahead", Ahead, (DateTime?)Ahead),
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1)),
        ]);
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("SUSPENDED")]
    public async Task AResume_EndsASuspensionStoredInAnotherCase(string state)
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        await StoreStateAsync("pump-suspended-tx:suspend", state);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(1)));

        (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Select(s => (s.OriginalId, s.State, s.StartTimestamp, s.EndTimestamp))
            .Should().Equal([("pump-suspended-tx:suspend", state, Now, (DateTime?)Now.AddHours(1))]);
    }

    [Theory]
    [InlineData(PumpFoldSpans.Suspensions)]
    [InlineData(PumpFoldSpans.SuspensionsAndLoopModes)]
    public async Task ASuspensionStoredInAnotherCase_StillOpen_DrawsTheRefoldWindowBackToItsStart(PumpFoldSpans spans)
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        await StoreStateAsync("pump-suspended-tx:suspend", "suspended");

        (await _spans.GetPumpModeWindowStartAsync(Now.AddHours(1), spans)).Should().Be(Now);
    }

    private async Task StoreStateAsync(string originalId, string state)
    {
        await _context.StateSpans.Where(s => s.LegacyId == originalId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.State, state));
        _context.ChangeTracker.Clear();
    }

    /// <summary>
    /// The ahead suspension arrives while the real one is open, and the store ends the real one at its
    /// start; the resume ends the ahead one at its own start, which releases the real one to end at the
    /// resume.
    /// </summary>
    [Fact]
    public async Task ARealSuspension_ThenTheAheadSuspension_ThenTheResume()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        await DecomposeAsync(PumpEvent("ahead", "Pump Suspend", Ahead));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(1)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:ahead", Ahead, (DateTime?)Ahead),
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1)),
        ]);
    }

    /// <summary>A suspension dated a day ahead does not stop a suspend and its resume in one batch.</summary>
    [Fact]
    public async Task TheAheadSuspensionFirst_ThenARealSuspensionAndItsResumeInOneBatch()
    {
        await DecomposeAsync(PumpEvent("ahead", "Pump Suspend", Ahead));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddHours(1)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:ahead", Ahead, (DateTime?)Ahead),
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1)),
        ]);
    }

    /// <summary>
    /// A resume dated a day ahead ends the real suspension when it arrived, not at a future time, and a
    /// later resume finds it ended.
    /// </summary>
    [Fact]
    public async Task AResumeDatedADayAhead_EndsTheRealSuspensionWhenItArrived()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("resume-ahead", "Pump Resume", Ahead));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1))]);

        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(2)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1))]);
    }

    /// <summary>
    /// A resume dated a day ahead that arrived below the millisecond ends the suspension at its arrival as
    /// the store keeps it. The suspend and the resume uploaded again together find that end and change nothing.
    /// </summary>
    [Fact]
    public async Task AResumeDatedADayAheadArrivingBelowTheMillisecond_EndsTheSuspensionOnceAcrossARefold()
    {
        var arrived = Now.AddHours(1).AddTicks(1_234_567);
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(arrived));
        await DecomposeAsync(PumpEvent("resume-ahead", "Pump Resume", Ahead));
        var ended = (DateTime?)RecordTime.AtMillisecond(arrived);

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, ended)]);

        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume-ahead", "Pump Resume", Ahead));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, ended)]);
        _logger.Verify(
            l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    /// <summary>
    /// A suspend and a resume dated a day ahead, arriving below the millisecond in one batch, end the
    /// suspension at the resume's arrival. The resume uploaded again on its own finds that end, a day before
    /// its own time, and writes nothing.
    /// </summary>
    [Fact]
    public async Task AResumeDatedADayAhead_UploadedAgainOnItsOwn_WritesNothingAndWarnsOfNothing()
    {
        var arrived = Now.AddHours(1).AddTicks(1_234_567);
        _clock.SetUtcNow(new DateTimeOffset(arrived));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume-ahead", "Pump Resume", Ahead));
        var ended = (DateTime?)RecordTime.AtMillisecond(arrived);

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, ended)]);

        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        var again = await DecomposeAsync(PumpEvent("resume-ahead", "Pump Resume", Ahead));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, ended)]);
        WrittenSpans(again).Should().BeEmpty();
        VerifyWarnings(Times.Never());
    }

    /// <summary>
    /// A resume dated a day ahead ends the suspension at its arrival. Sent again under a new legacy id with
    /// the same sync key, it updates its stored device event, which keeps that arrival, so it finds the end
    /// and writes nothing.
    /// </summary>
    [Fact]
    public async Task AResumeDatedADayAhead_SentAgainUnderANewIdWithItsSyncKey_WritesNothingAndWarnsOfNothing()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(Synced(PumpEvent("resume-ahead", "Pump Resume", Ahead)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1))]);

        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        var again = await DecomposeAsync(Synced(PumpEvent("resume-ahead-again", "Pump Resume", Ahead)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1))]);
        WrittenSpans(again).Should().BeEmpty();
        VerifyWarnings(Times.Never());

        static Treatment Synced(Treatment treatment)
        {
            treatment.DataSource = "pump-uploader";
            treatment.SyncIdentifier = "resume-sync";
            return treatment;
        }
    }

    /// <summary>A resume on the server's clock uploaded again on its own writes nothing and warns of nothing.</summary>
    [Fact]
    public async Task AResume_UploadedAgainOnItsOwn_WritesNothingAndWarnsOfNothing()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(1)));

        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        var again = await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(1)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1))]);
        WrittenSpans(again).Should().BeEmpty();
        VerifyWarnings(Times.Never());
    }

    /// <summary>A resume dated a day ahead with no suspension stored ends nothing and is warned of once.</summary>
    [Fact]
    public async Task AResumeDatedADayAhead_WithNoSuspensionStored_IsWarnedOfOnce()
    {
        var result = await DecomposeAsync(PumpEvent("resume-ahead", "Pump Resume", Ahead));

        (await SuspensionsAsync()).Should().BeEmpty();
        WrittenSpans(result).Should().BeEmpty();
        VerifyWarnings(Times.Once());
    }

    /// <summary>
    /// A resume dated a day ahead ends a suspension, then the pump suspends again on the server's clock. The
    /// resume uploaded again on its own does not end the later suspension, and warns of nothing.
    /// </summary>
    [Fact]
    public async Task AResumeDatedADayAhead_UploadedAgainOnItsOwn_LeavesALaterSuspensionOpen()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("resume-ahead", "Pump Resume", Ahead));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(90)));
        await DecomposeAsync(PumpEvent("later", "Pump Suspend", Now.AddMinutes(90)));

        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        var again = await DecomposeAsync(PumpEvent("resume-ahead", "Pump Resume", Ahead));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1)),
            ("pump-suspended-tx:later", Now.AddMinutes(90), (DateTime?)null),
        ]);
        WrittenSpans(again).Should().BeEmpty();
        VerifyWarnings(Times.Never());
    }

    /// <summary>
    /// A pump clock set an hour forward during a suspension dates the resume ahead. The suspension ends when
    /// the resume arrived.
    /// </summary>
    [Fact]
    public async Task APumpClockSetForwardDuringASuspension_EndsItWhenTheResumeArrived()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(90)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddMinutes(150)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(90))]);
    }

    /// <summary>
    /// A suspension dated a day ahead is stored, then a pump 10 minutes fast suspends and resumes. The real
    /// suspend is ahead of the bound too, but not of the day-ahead span, so it ends that span at its own
    /// start, and the resume ends the real suspension at its own time.
    /// </summary>
    [Fact]
    public async Task AFastPump_ASuspensionDatedADayAhead_EndsAtItsOwnStart_AndTheRealSuspensionOpensAndResumes()
    {
        var fast = TimeSpan.FromMinutes(10);
        await DecomposeAsync(PumpEvent("ahead", "Pump Suspend", Ahead));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(30)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now.AddMinutes(30) + fast));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(120)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddMinutes(120) + fast));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:ahead", Ahead, (DateTime?)Ahead),
            ("pump-suspended-tx:suspend", Now.AddMinutes(30) + fast, (DateTime?)(Now.AddMinutes(120) + fast)),
        ]);
    }

    /// <summary>
    /// A resume uploaded three hours late, dated before a suspension that is open, has a lead far below the
    /// suspension's. That does not put the suspension ahead of it: the suspension was not dated beyond the
    /// bound as it arrived, so it belongs to a later transition and stays open. A treatment gives no order
    /// (<see cref="PumpModeSpanClock"/>), so the resume of a pump clock set back during the suspension, dated
    /// before it too, leaves it open the same way.
    /// </summary>
    [Fact]
    public async Task AResumeUploadedLate_OrOfAPumpClockSetBack_DoesNotEndALaterSuspension()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddHours(-1)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)null)]);
    }

    /// <summary>
    /// A pump 6 or 60 minutes fast suspends, and an older resume of that pump, dated before the suspension
    /// arrived, arrives three hours late. It is an older transition, so it leaves the suspension open, and the
    /// real resume ends it.
    /// </summary>
    [Theory]
    [InlineData(6, 30)]
    [InlineData(60, 90)]
    public async Task AFastPump_AnOlderResumeArrivingLate_LeavesTheSuspensionForItsOwnResume(int minutesFast, int minutesOld)
    {
        var fast = TimeSpan.FromMinutes(minutesFast);
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now + fast));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(-minutesOld) + fast));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now + fast, (DateTime?)null)]);

        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(4)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(4) + fast));

        (await SuspensionsAsync()).Should().Equal(
            [("pump-suspended-tx:suspend", Now + fast, (DateTime?)(Now.AddHours(4) + fast))]);
    }

    /// <summary>
    /// A pump an hour fast suspends, and a resume of that pump half an hour older arrives three hours late.
    /// Dated after the suspension arrived, it cannot be told from a lagged newest resume, since a treatment
    /// gives no order (<see cref="PumpModeSpanClock"/>), so it overtakes the suspension, which ends at its own
    /// start.
    /// </summary>
    [Fact]
    public async Task AFastPump_AResumeArrivingLate_DatedAfterTheSuspensionArrived_WithNoOrder_EndsItAtItsOwnStart()
    {
        var fast = TimeSpan.FromHours(1);
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now + fast));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(-30) + fast));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now + fast, (DateTime?)(Now + fast))]);
    }

    /// <summary>
    /// A source that sends each event some minutes after its time, as a polling connector does, suspends and
    /// resumes after a suspension dated a day ahead was stored. Each transition arrived late but is newer than
    /// the ahead span, so the suspend ends that span at its own start and its resume ends the real suspension.
    /// </summary>
    [Theory]
    [InlineData(10)]
    [InlineData(30)]
    public async Task ALaggedSource_ASuspensionDatedADayAhead_EndsAtItsOwnStart_AndTheRealSuspensionResumes(int minutesLate)
    {
        var lag = TimeSpan.FromMinutes(minutesLate);
        await DecomposeAsync(PumpEvent("ahead", "Pump Suspend", Ahead));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1) + lag));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now.AddHours(1)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2) + lag));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(2)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:ahead", Ahead, (DateTime?)Ahead),
            ("pump-suspended-tx:suspend", Now.AddHours(1), (DateTime?)Now.AddHours(2)),
        ]);
    }

    /// <summary>
    /// A resume dated ahead that arrived before a real suspension came before it: decomposed again later,
    /// it does not end that suspension.
    /// </summary>
    [Fact]
    public async Task AResumeDatedAheadThatArrivedFirst_DoesNotEndALaterSuspensionWhenDecomposedAgain()
    {
        await DecomposeAsync(PumpEvent("resume-ahead", "Pump Resume", Ahead));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(1)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now.AddMinutes(1)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(PumpEvent("resume-ahead", "Pump Resume", Ahead));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now.AddMinutes(1), (DateTime?)null)]);
    }

    /// <summary>
    /// A suspension that starts after a resume but within the clock bound belongs to a later
    /// transition, which the older resume does not end.
    /// </summary>
    [Fact]
    public async Task AnOutOfOrderResume_DoesNotEndALaterSuspensionWithinTheBound()
    {
        var resumedAt = Now.AddHours(1);
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(resumedAt));
        await DecomposeAsync(PumpEvent("later", "Pump Suspend", resumedAt.AddMinutes(2)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", resumedAt));

        (await SuspensionsAsync()).Should().ContainSingle(s => s.Id == "pump-suspended-tx:later")
            .Which.End.Should().BeNull();
    }

    /// <summary>
    /// A pump whose clock runs fast (ten minutes, or an hour when it missed a daylight saving change)
    /// dates its suspend and its resume equally ahead, so its resume ends the suspension it opened.
    /// </summary>
    [Theory]
    [InlineData(10)]
    [InlineData(60)]
    public async Task AFastPump_ItsResumeEndsTheSuspensionItOpened(int minutesFast)
    {
        var fast = TimeSpan.FromMinutes(minutesFast);
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now + fast));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(90)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddMinutes(90) + fast));

        (await SuspensionsAsync()).Should().Equal(
            [("pump-suspended-tx:suspend", Now + fast, (DateTime?)(Now.AddMinutes(90) + fast))]);
    }

    /// <summary>
    /// A suspend and a resume at one instant in one batch leave a suspension that ends where it starts,
    /// which ends nothing in the store. The earlier open suspension its insert would have ended is ended
    /// by the resume.
    /// </summary>
    [Fact]
    public async Task ASuspendAndResumeAtOneInstant_EndTheEarlierOpenSuspensionAtThatInstant()
    {
        _clock.AdjustTime(new DateTimeOffset(Now.AddHours(-1)));
        await DecomposeAsync(PumpEvent("earlier", "Pump Suspend", Now.AddHours(-1)));
        _clock.AdjustTime(new DateTimeOffset(Now));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:earlier", Now.AddHours(-1), (DateTime?)Now),
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now),
        ]);
    }

    /// <summary>
    /// A suspension stored ended at its own start, between a batch's two suspensions, ends nothing in the
    /// store. The first stays open past it, so the resume between them ends the first, not the later one.
    /// </summary>
    [Fact]
    public async Task AStoredSuspensionEndedAtItsOwnStart_BetweenTwoOfABatch_LeavesTheFirstOpenForTheResume()
    {
        var between = Now.AddHours(1);
        await StoreSuspensionEndedAtItsOwnStartAsync(between);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(
            PumpEvent("first", "Pump Suspend", Now),
            PumpEvent("resume", "Pump Resume", Now.AddMinutes(90)),
            PumpEvent("last", "Pump Suspend", Now.AddHours(2)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:first", Now, (DateTime?)Now.AddMinutes(90)),
            ("pump-suspended-tx:between", between, (DateTime?)between),
            ("pump-suspended-tx:last", Now.AddHours(2), (DateTime?)null),
        ]);
    }

    /// <summary>
    /// With no later suspension in the batch, the first stays open past the stored one that ends at its own
    /// start, so the resume ends it.
    /// </summary>
    [Fact]
    public async Task AStoredSuspensionEndedAtItsOwnStart_AfterABatchSuspension_LeavesItOpenForTheResume()
    {
        var between = Now.AddHours(1);
        await StoreSuspensionEndedAtItsOwnStartAsync(between);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(PumpEvent("first", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddHours(2)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:first", Now, (DateTime?)Now.AddHours(2)),
            ("pump-suspended-tx:between", between, (DateTime?)between),
        ]);
    }

    /// <summary>
    /// A suspend and a resume at one instant are stored, then a suspend dated before them arrives late, with a
    /// later resume. The stored resume ends the late suspension, as it does when all four are uploaded together
    /// in order.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALateSuspendBeforeASuspendAndResumeAtOneInstant_EndsAtThatResume_AsInOrder(bool late)
    {
        var instant = Now.AddHours(1);
        Treatment[] pair = [PumpEvent("between", "Pump Suspend", instant), PumpEvent("between-resume", "Pump Resume", instant)];
        Treatment[] batch = [PumpEvent("first", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(90))];
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        if (late)
        {
            await DecomposeAsync(pair);
            await DecomposeAsync(batch);
        }
        else
        {
            await DecomposeAsync([batch[0], .. pair, batch[1]]);
        }

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:first", Now, (DateTime?)instant),
            ("pump-suspended-tx:between", instant, (DateTime?)instant),
        ]);
    }

    /// <summary>
    /// A suspension that ended before a new one starts is not ended again by it: the new one and its resume
    /// at one instant end nothing, so they do not reopen the suspension that ended.
    /// </summary>
    [Fact]
    public async Task ASuspendMovedBeforeAnotherOfItsUpload_LeavesTheOtherToTheResume()
    {
        await DecomposeAsync(PumpEvent("first", "Pump Suspend", Now.AddMinutes(-60)));

        await DecomposeAsync(
            PumpEvent("first", "Pump Suspend", Now.AddMinutes(-70)),
            PumpEvent("second", "Pump Suspend", Now.AddMinutes(-65)),
            PumpEvent("resume", "Pump Resume", Now.AddMinutes(-40)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:first", Now.AddMinutes(-70), (DateTime?)Now.AddMinutes(-65)),
            ("pump-suspended-tx:second", Now.AddMinutes(-65), (DateTime?)Now.AddMinutes(-40)),
        ]);
    }

    [Fact]
    public async Task ASuspensionThatEndedBeforeANewOne_IsNotReopenedBySuspendAndResumeAtOneInstant()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(
            PumpEvent("ended", "Pump Suspend", Now),
            PumpEvent("ended-resume", "Pump Resume", Now.AddMinutes(10)),
            PumpEvent("suspend", "Pump Suspend", Now.AddHours(2)),
            PumpEvent("resume", "Pump Resume", Now.AddHours(2)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:ended", Now, (DateTime?)Now.AddMinutes(10)),
            ("pump-suspended-tx:suspend", Now.AddHours(2), (DateTime?)Now.AddHours(2)),
        ]);
    }

    /// <summary>
    /// A suspension that starts at the instant of a new one is not before it, so the new one does not end it
    /// and both stay open until the resume, which ends them both.
    /// </summary>
    [Fact]
    public async Task ASuspensionStartingAtTheInstantOfANewOne_IsNotEndedByIt_AndTheResumeEndsBoth()
    {
        await DecomposeAsync(PumpEvent("first", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("same", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddHours(1)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:first", Now, (DateTime?)Now.AddHours(1)),
            ("pump-suspended-tx:same", Now, (DateTime?)Now.AddHours(1)),
        ]);
    }

    /// <summary>
    /// A second uploader's suspension at the instant of the first's, stored after the first's resume was folded,
    /// is ended by its own resume under another id, although a suspension already ends at that instant.
    /// </summary>
    [Fact]
    public async Task ASuspensionAtTheInstantOfOneAResumeAlreadyEnded_IsEndedByASecondResume()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("first", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("same", "Pump Suspend", Now), PumpEvent("resume-b", "Pump Resume", Now.AddHours(1)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:first", Now, (DateTime?)Now.AddHours(1)),
            ("pump-suspended-tx:same", Now, (DateTime?)Now.AddHours(1)),
        ]);
    }

    /// <summary>
    /// A second uploader dates the same suspension a second after the first, which the linker still takes for one
    /// event, and its own resume ends it although a suspension already ends at that instant.
    /// </summary>
    [Fact]
    public async Task ASuspensionASecondAfterOneAResumeAlreadyEnded_IsEndedByASecondResume()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("first", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("same", "Pump Suspend", Now.AddSeconds(1)), PumpEvent("resume-b", "Pump Resume", Now.AddHours(1)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:first", Now, (DateTime?)Now.AddHours(1)),
            ("pump-suspended-tx:same", Now.AddSeconds(1), (DateTime?)Now.AddHours(1)),
        ]);
    }

    /// <summary>
    /// A suspend dated just beyond the duplicate window of a suspension's start, inside that suspension once a resume
    /// ended it, is not a copy of its suspend: it opens no suspension over it, with its resume or without.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASuspendJustBeyondTheDuplicateWindow_InsideASuspensionAResumeEnded_OpensNothing(bool withResume)
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("first", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddHours(1)));
        var late = PumpEvent("late", "Pump Suspend", Now + DuplicateMatchingWindow.Width + TimeSpan.FromMilliseconds(1));

        await DecomposeAsync(withResume ? [late, PumpEvent("resume-b", "Pump Resume", Now.AddHours(1))] : [late]);

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:first", Now, (DateTime?)Now.AddHours(1))]);
    }

    /// <summary>
    /// Two uploaders' suspends at one instant are linked, and the resume ends both. The second uploader then sends
    /// its suspend again on its own, which the fold reads no stored span for, since its copy is hidden.
    /// </summary>
    [Fact]
    public async Task ALinkedSuspensionEndedByAResume_SentAgainOnItsOwn_StaysEnded_AndTheRepairKeepsThePumpRunning()
    {
        await using var dedupContext = _db.CreateContext();
        var linker = DeduplicationModules.Linker(dedupContext.AsFactory());
        var spans = new StateSpanRepository(_factory, linker, _audit, NullLogger<StateSpanRepository>.Instance);
        var decomposer = TreatmentDecomposerDoubles.Stored(
            _factory, linker, _audit,
            stateSpans: new StateSpanService(spans, NullLogger<StateSpanService>.Instance),
            time: _clock);
        Task DecomposeLinkedAsync(params Treatment[] treatments) =>
            decomposer.DecomposeBatchAsync([.. treatments], WriteOrigin.Live, default, new TreatmentDecomposition());

        await DecomposeLinkedAsync(PumpEvent("suspend-a", "Pump Suspend", Now));
        await DecomposeLinkedAsync(PumpEvent("suspend-b", "Pump Suspend", Now));
        (await _context.StateSpans.AsNoTracking().CountAsync(s => s.IsDuplicate)).Should().Be(1);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeLinkedAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(1)));

        await DecomposeLinkedAsync(PumpEvent("suspend-b", "Pump Suspend", Now));
        await DeduplicationModules.Reconciler(dedupContext.AsFactory()).RepairStateSpanPrimariesAsync();

        (await _context.StateSpans.AsNoTracking().Select(s => s.EndTimestamp).ToListAsync())
            .Should().Equal(Now.AddHours(1), Now.AddHours(1));
        (await spans.GetActiveAtAsync(StateSpanCategory.PumpMode, PumpModeState.Suspended.ToString(), Now.AddHours(2)))
            .Should().BeNull();
    }

    /// <summary>
    /// A connector page out of order stores a resume before the suspend dated before it. The suspend, sent on its
    /// own or in one upload with a later suspension and its resume, opens a suspension the stored resume ends.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALateSuspend_BeforeAStoredResume_EndsAtThatResume(bool oneBatch)
    {
        await StoreResumeBeforeItsSuspendAsync(oneBatch);

        List<(string?, DateTime, DateTime?)> expected = oneBatch
            ?
            [
                ("pump-suspended-tx:suspend", Now, Now.AddHours(1)),
                ("pump-suspended-tx:later", Now.AddHours(2), Now.AddHours(3)),
            ]
            : [("pump-suspended-tx:suspend", Now, Now.AddHours(1))];
        (await SuspensionsAsync()).Should().BeEquivalentTo(expected);
    }

    /// <summary>Each event of a late suspend before a stored resume, sent again once all are stored, writes nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEventOfALateSuspendBeforeAStoredResume_SentAgain_WritesNothingAndWarnsOfNothing(bool oneBatch)
    {
        var events = await StoreResumeBeforeItsSuspendAsync(oneBatch);
        var stored = await SuspensionsAsync();
        _logger.Invocations.Clear();

        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(5)));
        foreach (var treatment in events)
            WrittenSpans(await DecomposeAsync(treatment)).Should().BeEmpty();

        (await SuspensionsAsync()).Should().Equal(stored);
        VerifyWarnings(Times.Never());
    }

    /// <summary>
    /// A resume arrives late, dated inside a suspension a later resume ended: the pump delivered from the late
    /// resume, so the suspension ends at it. Sent again, either resume writes nothing.
    /// </summary>
    [Fact]
    public async Task ALateResume_InsideASuspensionALaterResumeEnded_EndsItAtItsOwnTime()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(2)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddHours(1)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1))]);
        VerifyWarnings(Times.Never());

        _logger.Invocations.Clear();
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(4)));
        WrittenSpans(await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(2)))).Should().BeEmpty();
        WrittenSpans(await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddHours(1)))).Should().BeEmpty();
        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1))]);
    }

    /// <summary>
    /// A resume arrives late, dated inside a suspension, then the suspend dated between it and the stored resume
    /// that ended that suspension: the late suspend opens a suspension the stored resume ends.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideTheCutOfALateResume_EndsAtTheStoredResume()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(2)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(90)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(90), (DateTime?)Now.AddHours(2)),
        ]);
    }

    /// <summary>
    /// A resume arrives late, dated inside a suspension the store ended at the next suspension: the pump
    /// delivered from the late resume, so the suspension ends at it.
    /// </summary>
    [Fact]
    public async Task ALateResume_InsideASuspensionTheStoreEndedAtTheNext_EndsItAtItsOwnTime()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(PumpEvent("next", "Pump Suspend", Now.AddHours(2)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddHours(1)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1)),
            ("pump-suspended-tx:next", Now.AddHours(2), (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A suspension with no resume stored, ended by hand, keeps that end when a resume dated inside it arrives
    /// late: no stored record gave the end, so it may be one a person set.
    /// </summary>
    [Fact]
    public async Task ALateResume_InsideASuspensionEndedByHand_KeepsThatEnd()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        await _context.StateSpans.Where(s => s.LegacyId == "pump-suspended-tx:suspend")
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.EndTimestamp, Now.AddHours(2)));
        _context.ChangeTracker.Clear();
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));

        var result = await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddHours(1)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(2))]);
        WrittenSpans(result).Should().BeEmpty();
    }

    /// <summary>
    /// A suspend arrives late, dated inside a suspension its resume already ended. It opens no suspension over
    /// that one, and sent again writes nothing.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideASuspensionItsResumeEnded_OpensNothing()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(2)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));

        WrittenSpans(await DecomposeAsync(PumpEvent("suspend-late", "Pump Suspend", Now.AddHours(1)))).Should().BeEmpty();
        WrittenSpans(await DecomposeAsync(PumpEvent("suspend-late", "Pump Suspend", Now.AddHours(1)))).Should().BeEmpty();

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(2))]);
    }

    /// <summary>
    /// A suspend and its resume arrive late, the suspend dated inside a suspension a resume ended and the resume
    /// after it. The late suspension starts where that one ends and ends at its own resume.
    /// </summary>
    [Fact]
    public async Task ALateSuspendInsideAnEndedSuspension_ResumedAfterIt_RunsFromItsEndToItsResume()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(20)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)), PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(15)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(10)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(10), (DateTime?)Now.AddMinutes(15)),
        ]);
    }

    /// <summary>
    /// A suspend and its resume arrive late, both dated inside a suspension a resume ended. The late suspension
    /// ends inside that one, so it opens nothing, and its resume cuts that one.
    /// </summary>
    [Fact]
    public async Task ALateSuspendAndResume_InsideAnEndedSuspension_OpenNothingAndCutIt()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(20)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(3)), PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(7)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(7))]);
    }

    /// <summary>
    /// A suspend, its resume and a later resume arrive late, the suspend and its resume dated inside a suspension a
    /// resume ended. The late suspension's own resume is the first after it, so it opens nothing.
    /// </summary>
    [Fact]
    public async Task ALateSuspendAndResumeInsideAnEndedSuspension_WithALaterResume_OpenNothing()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(3)),
            PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(7)),
            PumpEvent("resume-later", "Pump Resume", Now.AddMinutes(50)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(7))]);
    }

    /// <summary>
    /// A late suspend is dated inside a suspension a resume ended, which ends inside a suspension another writer
    /// stored and a resume ended. It starts where the second ends, and ends at its own resume, not at the resume that
    /// ended the first.
    /// </summary>
    [Fact]
    public async Task ALateSuspendInsideTwoEndedSuspensions_RunsFromTheLaterEndToItsOwnResume()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(20)));
        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = Now.AddMinutes(8),
            EndTimestamp = Now.AddMinutes(20),
            Source = "other",
            OriginalId = "other-suspension",
        }, WriteOrigin.Live);
        await DecomposeAsync(PumpEvent("resume-other", "Pump Resume", Now.AddMinutes(20)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(30)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)), PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(25)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(10)),
            ("other-suspension", Now.AddMinutes(8), (DateTime?)Now.AddMinutes(20)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(20), (DateTime?)Now.AddMinutes(25)),
        ]);
    }

    /// <summary>
    /// The fold reads the stored resume after a late event only when the event is dated strictly inside an ended
    /// suspension: not at its start or its end, nor after it.
    /// </summary>
    [Theory]
    [InlineData(30, true)]
    [InlineData(0, false)]
    [InlineData(60, false)]
    [InlineData(90, false)]
    public async Task ALateEvent_ReadsTheResumeAfterItOnlyInsideAnEndedSuspension(int minutes, bool reads)
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(60)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(120)));
        _eventCalls.Clear();

        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(minutes)));

        _eventCalls.Any(c => c.Name == nameof(IDeviceEventRepository.GetFirstKeyedAfterAsync)).Should().Be(reads);
    }

    /// <summary>
    /// A lone suspend arrives late, dated inside a suspension the store ended at the next one, which starts where it
    /// ends. Moved to that end, the late suspension would start inside the next one, so it opens nothing.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideASuspensionTheStoreEnded_OpensNothing()
    {
        await StoreSuspensionTheStoreEndsAsync();

        await DecomposeAsync(PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(20)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(60)),
            ("pump-suspended-tx:next", Now.AddMinutes(60), (DateTime?)Now.AddMinutes(90)),
        ]);
    }

    /// <summary>
    /// A repeated suspend, a later suspend and its resume arrive late, the first dated inside a suspension its resume
    /// ended. A suspend comes between that end and the first resume after it, so the repeated suspend has no
    /// resume of its own after that end and opens nothing.
    /// </summary>
    [Fact]
    public async Task ALateRepeatedSuspend_WithALaterSuspendBeforeTheNextResume_OpensNothing()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)),
            PumpEvent("suspend-later", "Pump Suspend", Now.AddMinutes(40)),
            PumpEvent("resume-later", "Pump Resume", Now.AddMinutes(50)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(10)),
            ("pump-suspended-tx:suspend-later", Now.AddMinutes(40), (DateTime?)Now.AddMinutes(50)),
        ]);
    }

    /// <summary>
    /// The same, with a resume another writer stored between the end and the later suspend. The resume the late
    /// suspension takes as its own is not one the fold folds again, so the suspension ends there.
    /// </summary>
    [Fact]
    public async Task ALateRepeatedSuspend_WithAnotherWritersResumeAfterTheEnd_EndsAtThatResume()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(15)));
        await DecomposeAsync(PumpEvent("resume-other", "Pump Resume", Now.AddMinutes(15)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)),
            PumpEvent("suspend-later", "Pump Suspend", Now.AddMinutes(40)),
            PumpEvent("resume-later", "Pump Resume", Now.AddMinutes(50)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(10)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(10), (DateTime?)Now.AddMinutes(15)),
            ("pump-suspended-tx:suspend-later", Now.AddMinutes(40), (DateTime?)Now.AddMinutes(50)),
        ]);
    }

    /// <summary>
    /// A suspend arrives late, dated inside a suspension a person shortened by hand. It puts back none of the time
    /// the person removed.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideASuspensionShortenedByHand_PutsNothingBack()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(30)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(30)));
        await _context.StateSpans.Where(s => s.LegacyId == "pump-suspended-tx:suspend")
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.EndTimestamp, Now.AddMinutes(20)));
        _context.ChangeTracker.Clear();
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(20))]);
    }

    /// <summary>
    /// A late suspend and its resume are dated inside a suspension a resume ended, with a span of another pump mode
    /// around that end. Only a suspension holds the moved start, so the late suspension runs from that end to its
    /// resume.
    /// </summary>
    [Fact]
    public async Task ALateSuspendInsideAnEndedSuspension_WithAModeSpanAroundItsEnd_RunsToItsResume()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Automatic.ToString(),
            StartTimestamp = Now.AddMinutes(-30),
            EndTimestamp = Now.AddMinutes(60),
            Source = "other",
            OriginalId = "automatic",
        }, WriteOrigin.Live);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)), PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(15)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(10)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(10), (DateTime?)Now.AddMinutes(15)),
        ]);
    }

    /// <summary>
    /// A late suspend is dated inside a suspension a resume ended, where another writer's suspension starts at that
    /// end and is still open. The open one holds the moved start, so the late suspend opens nothing.
    /// </summary>
    [Fact]
    public async Task ALateSuspendInsideAnEndedSuspension_WithAnOpenOneFromItsEnd_OpensNothing()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(20)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(20)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(21)));
        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = Now.AddMinutes(20),
            Source = "other",
            OriginalId = "other-suspension",
        }, WriteOrigin.Live);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(20)),
            ("other-suspension", Now.AddMinutes(20), (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A late suspend is dated inside a suspension the store ended at the next one, which its resume ended, and a
    /// resume after that arrives with it. It starts past both, and that resume is its own, with no suspend between.
    /// </summary>
    [Fact]
    public async Task ALateSuspendInsideASuspensionTheStoreEnded_PastTheNext_RunsToItsOwnResume()
    {
        await StoreSuspensionTheStoreEndsAsync();

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(20)), PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(100)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(60)),
            ("pump-suspended-tx:next", Now.AddMinutes(60), (DateTime?)Now.AddMinutes(90)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(90), (DateTime?)Now.AddMinutes(100)),
        ]);
    }

    /// <summary>
    /// A late repeated suspend is dated inside a suspension a resume ended, and a second suspend in the same upload is
    /// dated at that end. The second has the resume after it, so the repeated one opens nothing and the second runs
    /// to that resume.
    /// </summary>
    [Fact]
    public async Task ALateRepeatedSuspend_WithASuspendAtTheEnd_LeavesTheResumeToThatSuspend()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)),
            PumpEvent("suspend-again", "Pump Suspend", Now.AddMinutes(10)),
            PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(15)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(10)),
            ("pump-suspended-tx:suspend-again", Now.AddMinutes(10), (DateTime?)Now.AddMinutes(15)),
        ]);
    }

    /// <summary>
    /// A late suspend and its resume are dated inside a suspension a resume ended, with another writer's suspension
    /// stored between that end and the resume. That one comes between, so the late suspend opens nothing.
    /// </summary>
    [Fact]
    public async Task ALateSuspendInsideAnEndedSuspension_WithAnotherSuspensionBeforeItsResume_OpensNothing()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        await StoreOtherSuspensionAsync(Now.AddMinutes(12), Now.AddMinutes(13));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)), PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(15)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(10)),
            ("other-suspension", Now.AddMinutes(12), (DateTime?)Now.AddMinutes(13)),
        ]);
    }

    /// <summary>
    /// The same, with another writer's suspension from the late resume's time or after it. It does not come between,
    /// so the late suspension runs from the end to its resume.
    /// </summary>
    [Theory]
    [InlineData(12)]
    [InlineData(15)]
    public async Task ALateSuspendInsideAnEndedSuspension_WithAnotherSuspensionFromItsResume_RunsToItsResume(int resumeMinute)
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        await StoreOtherSuspensionAsync(Now.AddMinutes(15), Now.AddMinutes(20));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)),
            PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(resumeMinute)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(10)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(10), (DateTime?)Now.AddMinutes(resumeMinute)),
            ("other-suspension", Now.AddMinutes(15), (DateTime?)Now.AddMinutes(20)),
        ]);
    }

    /// <summary>
    /// A late suspend and a resume dated at the same time arrive inside a suspension a resume ended, with a later
    /// resume. The resume folds first and cuts the ended suspension, and the suspend opens the rest of it. The later
    /// resume finds the pump delivering.
    /// </summary>
    [Fact]
    public async Task ALateSuspendInsideAnEndedSuspension_WithAResumeAtItsTime_OpensTheRestOfIt()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)),
            PumpEvent("resume-same", "Pump Resume", Now.AddMinutes(5)),
            PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(15)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(5)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(5), (DateTime?)Now.AddMinutes(10)),
        ]);
    }

    /// <summary>
    /// A suspend and a resume dated at one instant inside a suspension a resume ended split it there, in either
    /// order of the upload, and leave no suspension that ends where it starts.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateSuspendAndResumeAtOneInstant_InsideAnEndedSuspension_SplitItInEitherOrder(bool suspendFirst)
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(60)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(70)));
        var suspend = PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(30));
        var resume = PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(30));

        await DecomposeAsync(suspendFirst ? [suspend, resume] : [resume, suspend]);

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(30)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(30), (DateTime?)Now.AddMinutes(60)),
        ]);
    }

    /// <summary>
    /// A late suspend inside a suspension a resume ended arrives with its resume and a suspend dated at that resume.
    /// That suspend is not before the resume, so the late suspension runs to it, and the suspend opens its own.
    /// </summary>
    [Fact]
    public async Task ALateSuspendInsideAnEndedSuspension_WithASuspendAtItsResume_RunsToThatResume()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)),
            PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(15)),
            PumpEvent("suspend-again", "Pump Suspend", Now.AddMinutes(15)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(10)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(10), (DateTime?)Now.AddMinutes(15)),
            ("pump-suspended-tx:suspend-again", Now.AddMinutes(15), (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A resume dated a day ahead ends a suspension when it arrived. A lone suspend dated inside that suspension
    /// arrives late. The only resume after it is the one that ended that suspension, so it opens nothing, and
    /// nothing runs to the day ahead.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideASuspensionADayAheadResumeEnded_OpensNothing()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));
        await DecomposeAsync(PumpEvent("resume-ahead", "Pump Resume", Ahead));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(120)));

        await DecomposeAsync(PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(20)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(60))]);
    }

    /// <summary>
    /// A late suspend dated inside a suspension a resume ended arrives with its own resume, dated a day ahead.
    /// The late suspension ends when that resume arrived, not a day ahead.
    /// </summary>
    [Fact]
    public async Task ALateSuspendInsideAnEndedSuspension_WithItsOwnResumeDatedADayAhead_EndsWhenThatArrived()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(10)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(10)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));

        await DecomposeAsync(PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(5)), PumpEvent("resume-ahead", "Pump Resume", Ahead));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(10)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(10), (DateTime?)Now.AddMinutes(60)),
        ]);
    }

    /// <summary>Stores a suspension another writer ended, with no record that ended it.</summary>
    private async Task StoreOtherSuspensionAsync(DateTime start, DateTime end)
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(30)));
        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = start,
            EndTimestamp = end,
            Source = "other",
            OriginalId = "other-suspension",
        }, WriteOrigin.Live);
    }

    /// <summary>
    /// A late upload holds a resume, a suspend and a resume, all dated inside a suspension the store ended at the
    /// next one. The first resume cuts it, and the suspension the suspend opens ends at the second resume.
    /// </summary>
    [Fact]
    public async Task ALateResumeSuspendAndResume_InsideASuspensionTheStoreEnded_EachTakeEffect()
    {
        await StoreSuspensionTheStoreEndsAsync();

        await DecomposeAsync(
            PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(10)),
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(20)),
            PumpEvent("resume-late-again", "Pump Resume", Now.AddMinutes(30)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(10)),
            ("pump-suspended-tx:suspend-late", Now.AddMinutes(20), (DateTime?)Now.AddMinutes(30)),
            ("pump-suspended-tx:next", Now.AddMinutes(60), (DateTime?)Now.AddMinutes(90)),
        ]);
    }

    /// <summary>
    /// A suspend opened inside the cut of a suspension the store ended at the next one ends where that one starts,
    /// as the store ends it, so the store holds which span ended it.
    /// </summary>
    [Fact]
    public async Task ALateSuspendInsideTheCutOfASuspensionTheStoreEnded_IsEndedByTheStore()
    {
        await StoreSuspensionTheStoreEndsAsync();

        await DecomposeAsync(
            PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(10)), PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(20)));

        var late = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Single(s => s.OriginalId == "pump-suspended-tx:suspend-late");
        late.EndTimestamp.Should().Be(Now.AddMinutes(60));
        late.SupersededById.Should().NotBeNull();
    }

    /// <summary>
    /// A late suspend before a stored suspension and a resume at that suspension's start arrive together. The store
    /// ends the late suspension where that one starts, so the store holds which span ended it.
    /// </summary>
    [Fact]
    public async Task ALateSuspendAndAResumeAtTheNextSuspension_LeaveItsEndToTheStore()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(90)));
        await DecomposeAsync(PumpEvent("next", "Pump Suspend", Now.AddMinutes(60)), PumpEvent("next-resume", "Pump Resume", Now.AddMinutes(90)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(100)));

        await DecomposeAsync(
            PumpEvent("suspend-late", "Pump Suspend", Now.AddMinutes(30)), PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(60)));

        var late = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Single(s => s.OriginalId == "pump-suspended-tx:suspend-late");
        late.EndTimestamp.Should().Be(Now.AddMinutes(60));
        late.SupersededById.Should().NotBeNull();
    }

    /// <summary>
    /// A resume arrives late, dated inside a suspension a resume ended, after a suspend repeated during that
    /// suspension which opened nothing. The fold reads the resume past the repeated suspend, so it knows a record
    /// ended the suspension and cuts it, and the repeated suspend opens the rest of it.
    /// </summary>
    [Fact]
    public async Task ALateResume_InsideASuspensionAResumeEndedPastARepeatedSuspend_CutsItAndOpensThatSuspend()
    {
        await StoreSuspensionPastARepeatedSuspendAsync();

        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(40)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(CutAndReopened);
    }

    /// <summary>The late resume, and then the repeated suspend, sent again write nothing.</summary>
    [Fact]
    public async Task ASuspendOpenedInsideACut_IsNotWrittenAgainByAResend()
    {
        await StoreSuspensionPastARepeatedSuspendAsync();
        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(40)));

        WrittenSpans(await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(40)))).Should().BeEmpty();
        WrittenSpans(await DecomposeAsync(PumpEvent("suspend-again", "Pump Suspend", Now.AddMinutes(50)))).Should().BeEmpty();

        (await SuspensionsAsync()).Should().BeEquivalentTo(CutAndReopened);
    }

    /// <summary>The stored suspends inside a cut are read once, with the upload's own reads.</summary>
    [Fact]
    public async Task ALateResumeThatCuts_ReadsTheStoredSuspendsInsideTheCutOnce()
    {
        await StoreSuspensionPastARepeatedSuspendAsync();
        _eventCalls.Clear();

        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(40)));

        _eventCalls.Count(c => c.Name == nameof(IDeviceEventRepository.GetKeyedTimelineAsync)).Should().Be(2);
        _eventCalls.Count(c => c.Name == nameof(IDeviceEventRepository.GetFirstKeyedAfterAsync)).Should().Be(1);
    }

    /// <summary>A repeated suspend whose event a person deleted opens nothing inside the cut.</summary>
    [Fact]
    public async Task ALateResumeThatCuts_LeavesADeletedSuspendClosed()
    {
        await StoreSuspensionPastARepeatedSuspendAsync();
        await _context.DeviceEvents.Where(e => e.LegacyId == "suspend-again")
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, Now.AddMinutes(75)));
        _context.ChangeTracker.Clear();

        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(40)));

        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(40))]);
    }

    /// <summary>
    /// A stored suspend inside a cut whose span a person deleted opens nothing, is not counted as a refused write,
    /// and takes no time from a stored suspend after it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALateResumeThatCuts_LeavesASuspendWhoseSpanWasDeletedClosed(bool suspendAfterIt)
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(50)));
        await DecomposeAsync(PumpEvent("deleted", "Pump Suspend", Now.AddMinutes(50)));
        var deleted = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Single();
        _context.ActingAs(_audit);
        await _spans.DeleteStateSpanAsync(deleted.Id!, WriteOrigin.Live);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddMinutes(60)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(70)));
        if (suspendAfterIt)
            await DecomposeAsync(PumpEvent("after", "Pump Suspend", Now.AddMinutes(55)));

        var result = await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(40)));

        result.SkippedDeleted.Should().Be(0);
        List<(string? Id, DateTime Start, DateTime? End)> expected = [("pump-suspended-tx:suspend", Now, Now.AddMinutes(40))];
        if (suspendAfterIt)
            expected.Add(("pump-suspended-tx:after", Now.AddMinutes(55), Now.AddMinutes(60)));
        (await SuspensionsAsync()).Should().BeEquivalentTo(expected);
    }

    /// <summary>
    /// A suspend sent again whose span a person deleted opens nothing, and the suspend before it in the upload runs to
    /// the upload's resume, not to the stored suspension after that.
    /// </summary>
    [Fact]
    public async Task ASuspendWhoseSpanWasDeleted_SentAgainBeforeAStoredSuspension_LeavesTheOneBeforeItToItsResume()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(20)));
        await DecomposeAsync(PumpEvent("deleted", "Pump Suspend", Now.AddMinutes(20)));
        var deleted = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Single();
        _context.ActingAs(_audit);
        await _spans.DeleteStateSpanAsync(deleted.Id!, WriteOrigin.Live);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(70)));
        await DecomposeAsync(PumpEvent("next", "Pump Suspend", Now.AddMinutes(70)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(80)));

        await DecomposeAsync(
            PumpEvent("suspend", "Pump Suspend", Now.AddMinutes(10)),
            PumpEvent("deleted", "Pump Suspend", Now.AddMinutes(20)),
            PumpEvent("resume", "Pump Resume", Now.AddMinutes(40)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now.AddMinutes(10), (DateTime?)Now.AddMinutes(40)),
            ("pump-suspended-tx:next", Now.AddMinutes(70), null),
        ]);
    }

    /// <summary>
    /// The span of a suspend sent again after a person deleted it stays deleted and is counted as skipped, though the
    /// fold leaves it out.
    /// </summary>
    [Fact]
    public async Task ASuspendWhoseSpanWasDeleted_SentAgainAfterAnotherSuspend_IsCountedAsSkipped()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(20)));
        await DecomposeAsync(PumpEvent("deleted", "Pump Suspend", Now.AddMinutes(20)));
        var deleted = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Single();
        _context.ActingAs(_audit);
        await _spans.DeleteStateSpanAsync(deleted.Id!, WriteOrigin.Live);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(80)));

        var result = await DecomposeAsync(
            PumpEvent("suspend", "Pump Suspend", Now.AddMinutes(10)),
            PumpEvent("deleted", "Pump Suspend", Now.AddMinutes(20)),
            PumpEvent("resume", "Pump Resume", Now.AddMinutes(40)));

        result.SkippedDeleted.Should().Be(1);
        (await SuspensionsAsync()).Should().Equal(
            [("pump-suspended-tx:suspend", Now.AddMinutes(10), (DateTime?)Now.AddMinutes(40))]);
    }

    /// <summary>
    /// The fold asks which spans a person deleted once, and only for an upload whose suspend can end another
    /// suspension: a second one of the upload, or one that is open. The stored events end five minutes before it.
    /// </summary>
    [Theory]
    [InlineData("", "S", 0)]
    [InlineData("S R", "S", 0)]
    [InlineData("S R", "S R", 0)]
    [InlineData("S", "R", 0)]
    [InlineData("S", "S", 1)]
    [InlineData("S", "S R", 1)]
    [InlineData("", "S R S", 1)]
    public async Task AnUpload_AsksForDeletedSpansOnlyWhenItsSuspendCanEndAnotherSuspension(
        string stored, string upload, int expected)
    {
        await DecomposeAsync(PumpEvent("first", "Pump Resume", Now.AddMinutes(-60)));
        foreach (var treatment in Events(stored, "stored", Now.AddMinutes(-30)))
            await DecomposeAsync(treatment);
        var withNoSuspend = await HeldSpanLookupsAsync(PumpEvent("first", "Pump Resume", Now.AddMinutes(-60)));

        var lookups = await HeldSpanLookupsAsync(Events(upload, "upload", Now.AddMinutes(-5)));

        (lookups - withNoSuspend).Should().Be(expected);

        static Treatment[] Events(string letters, string id, DateTime from) =>
            [.. letters.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select((letter, i) =>
                PumpEvent($"{id}-{i}", letter == "S" ? "Pump Suspend" : "Pump Resume", from.AddMinutes(i)))];
    }

    /// <summary>
    /// A late resume cuts a suspension that covered a stored suspend, in an upload that sends one other suspend again,
    /// whose span a person deleted. One lookup finds the held span of the first and the deleted span of the second.
    /// </summary>
    [Fact]
    public async Task ALateResumeThatCuts_WithASuspendWhoseSpanWasDeleted_AsksForBothInOneLookup()
    {
        var from = Now.AddMinutes(-90);
        await DecomposeAsync(PumpEvent("deleted", "Pump Suspend", from.AddMinutes(20)));
        var deleted = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Single();
        _context.ActingAs(_audit);
        await _spans.DeleteStateSpanAsync(deleted.Id!, WriteOrigin.Live);
        await DecomposeAsync(PumpEvent("first", "Pump Suspend", from), PumpEvent("end", "Pump Resume", from.AddMinutes(60)));
        await DecomposeAsync(PumpEvent("covered", "Pump Suspend", from.AddMinutes(30)));
        var withNoSuspend = await HeldSpanLookupsAsync(PumpEvent("end", "Pump Resume", from.AddMinutes(60)));

        var lookups = await HeldSpanLookupsAsync(
            PumpEvent("late", "Pump Resume", from.AddMinutes(10)),
            PumpEvent("deleted", "Pump Suspend", from.AddMinutes(20)));

        (lookups - withNoSuspend).Should().Be(1);
        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:first", from, (DateTime?)from.AddMinutes(10)),
            ("pump-suspended-tx:covered", from.AddMinutes(30), from.AddMinutes(60)),
        ]);
    }

    /// <summary>How often decomposing <paramref name="upload"/> asks which spans are held or deleted.</summary>
    private async Task<int> HeldSpanLookupsAsync(params Treatment[] upload)
    {
        _statements.Clear();
        await DecomposeAsync(upload);
        return _statements.Count("SELECT", s => s.Contains("\"state_spans\"") && s.Contains("AS \"Live\""));
    }

    /// <summary>
    /// A stored suspend that opens inside a cut leaves alone an open suspension a source with a clock ahead stored
    /// after it arrived.
    /// </summary>
    [Fact]
    public async Task ALateResumeThatCuts_LeavesASuspensionDatedAheadOpen()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(51)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddMinutes(51)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(52)));
        await DecomposeAsync(PumpEvent("suspend-again", "Pump Suspend", Now.AddMinutes(50)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(100)));
        await DecomposeAsync(PumpEvent("ahead", "Pump Suspend", Ahead));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(120)));

        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(40)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(40)),
            ("pump-suspended-tx:suspend-again", Now.AddMinutes(50), Now.AddMinutes(51)),
            ("pump-suspended-tx:ahead", Ahead, null),
        ]);
    }

    /// <summary>
    /// Two resumes dated a day ahead in one upload, both arriving when the first ends the real suspension. The second
    /// ends the suspension dated between them, whether the first shares its instant inside one the store ended or not.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoResumesDatedAheadInOneUpload_TheSecondEndsTheSuspensionBetweenThem(bool atTheFirstResume)
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        if (atTheFirstResume)
        {
            _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(1)));
            await DecomposeAsync(PumpEvent("ahead", "Pump Suspend", Ahead.AddMinutes(100)));
        }

        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(3)));
        var between = Ahead.AddMinutes(atTheFirstResume ? 50 : 60);

        await DecomposeAsync(
            PumpEvent("between", "Pump Suspend", between),
            PumpEvent("first-resume", "Pump Resume", Ahead.AddMinutes(50)),
            PumpEvent("second-resume", "Pump Resume", Ahead.AddMinutes(80)));

        List<(string? Id, DateTime Start, DateTime? End)> expected =
        [
            ("pump-suspended-tx:suspend", Now, Now.AddMinutes(3)),
            ("pump-suspended-tx:between", between, between),
        ];
        if (atTheFirstResume)
            expected.Add(("pump-suspended-tx:ahead", Ahead.AddMinutes(100), Ahead.AddMinutes(100)));
        (await SuspensionsAsync()).Should().BeEquivalentTo(expected);
    }

    /// <summary>
    /// The upload that takes a moved span's time back reads what any upload that cuts reads, and its resume, or the
    /// moved suspend, sent again writes nothing.
    /// </summary>
    [Fact]
    public async Task ALateResumeThatTakesAMovedSpanBack_ReadsAsAnyCut_AndWritesNothingWhenSentAgain()
    {
        await StoreMovedSuspensionAsync();
        _eventCalls.Clear();

        await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(40)));

        _eventCalls.Count(c => c.Name == nameof(IDeviceEventRepository.GetKeyedTimelineAsync)).Should().Be(2);
        _eventCalls.Count(c => c.Name == nameof(IDeviceEventRepository.GetFirstKeyedAfterAsync)).Should().Be(1);
        OpenerReads("moved").Should().Be(0);
        List<(string? Id, DateTime Start, DateTime? End)> expected =
        [
            ("pump-suspended-tx:suspend", Now, Now.AddMinutes(40)),
            ("pump-suspended-tx:moved", Now.AddMinutes(50), Now.AddMinutes(60)),
        ];
        (await SuspensionsAsync()).Should().BeEquivalentTo(expected);

        WrittenSpans(await DecomposeAsync(PumpEvent("resume-late", "Pump Resume", Now.AddMinutes(40)))).Should().BeEmpty();
        WrittenSpans(await DecomposeAsync(PumpEvent("moved", "Pump Suspend", Now.AddMinutes(50)))).Should().BeEmpty();
        (await SuspensionsAsync()).Should().BeEquivalentTo(expected);
    }

    /// <summary>
    /// The fold reads the suspend that opened an ended suspension only for a suspend dated inside one that starts at a
    /// resume, and reads nothing more for a suspend or a resume after every stored one.
    /// </summary>
    [Theory]
    [InlineData("Pump Suspend", 80, 1, 1)]
    [InlineData("Pump Suspend", 30, 0, 1)]
    [InlineData("Pump Resume", 30, 0, 1)]
    [InlineData("Pump Suspend", 100, 0, 0)]
    [InlineData("Pump Resume", 100, 0, 0)]
    public async Task AnEvent_ReadsTheSuspendOfAnEndedSuspensionOnlyWhenItIsASuspendInsideOneThatStartsAtAResume(
        string eventType, int minutes, int openerReads, int resumeReads)
    {
        await StoreMovedSuspensionAsync();
        _eventCalls.Clear();

        await DecomposeAsync(PumpEvent("event", eventType, Now.AddMinutes(minutes)));

        (OpenerReads("suspend") + OpenerReads("moved")).Should().Be(openerReads);
        _eventCalls.Count(c => c.Name == nameof(IDeviceEventRepository.GetFirstKeyedAfterAsync)).Should().Be(resumeReads);
    }

    /// <summary>
    /// A late suspend before a stored suspend reads the stored resume after it only when that suspend has no span to
    /// end it.
    /// </summary>
    [Theory]
    [InlineData(true, 1, 70)]
    [InlineData(false, 0, 20)]
    public async Task ALateSuspend_BeforeAStoredSuspend_ReadsTheResumeAfterItOnlyWhenThatOneHasNoSpan(
        bool deleted, int reads, int endsAt)
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(20)));
        await DecomposeAsync(PumpEvent("next", "Pump Suspend", Now.AddMinutes(20)));
        if (deleted)
            await DeleteOnlySuspensionAsync();
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(70)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddMinutes(70)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(80)));
        _eventCalls.Clear();

        await DecomposeAsync(PumpEvent("late", "Pump Suspend", Now.AddMinutes(10)));

        _eventCalls.Count(c => c.Name == nameof(IDeviceEventRepository.GetFirstKeyedAfterAsync)).Should().Be(reads);
        (await SuspensionsAsync()).Should().ContainSingle(s => s.Id == "pump-suspended-tx:late")
            .Which.End.Should().Be(Now.AddMinutes(endsAt));
    }

    /// <summary>
    /// A late suspend before a suspend whose span a person deleted, with more spans of other pump modes after it than
    /// the fold reads, then a suspension another writer ended before the stored resume. It ends where that one starts.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_BeforeASuspendWhoseSpanWasDeleted_ManySpansBeforeAnotherSuspension_EndsWhereItStarts()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(2)));
        await DecomposeAsync(PumpEvent("deleted", "Pump Suspend", Now.AddMinutes(2)));
        await DeleteOnlySuspensionAsync();
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        for (var i = 0; i < 12; i++)
        {
            await _spans.UpsertStateSpanAsync(new StateSpan
            {
                Category = StateSpanCategory.PumpMode,
                State = (i % 2 == 0 ? PumpModeState.Automatic : PumpModeState.Manual).ToString(),
                StartTimestamp = Now.AddMinutes(5 + (10 * i)),
                EndTimestamp = Now.AddMinutes(15 + (10 * i)),
                Source = "other",
                OriginalId = $"mode-{i}",
            }, WriteOrigin.Live);
        }

        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = Now.AddMinutes(150),
            EndTimestamp = Now.AddMinutes(160),
            Source = "other",
            OriginalId = "other-suspension",
        }, WriteOrigin.Live);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(3)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(4)));

        await DecomposeAsync(PumpEvent("late", "Pump Suspend", Now));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:late", Now, (DateTime?)Now.AddMinutes(150)),
            ("other-suspension", Now.AddMinutes(150), (DateTime?)Now.AddMinutes(160)),
        ]);
    }

    /// <summary>How often the stored event <paramref name="id"/>, not of the upload, was read by its id.</summary>
    private int OpenerReads(string id) =>
        _eventCalls.Count(c => c.Name == nameof(IDeviceEventRepository.GetByLegacyIdsPastClampAsync)
            && c.Args![0] is IEnumerable<string> ids && ids.Contains(id));

    /// <summary>
    /// A suspension from now for an hour, then a suspend dated ten minutes before its end with a resume half an hour
    /// after it, whose span runs between the two resumes.
    /// </summary>
    private async Task StoreMovedSuspensionAsync()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(120)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(60)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(130)));
        await DecomposeAsync(PumpEvent("moved", "Pump Suspend", Now.AddMinutes(50)), PumpEvent("moved-resume", "Pump Resume", Now.AddMinutes(90)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(140)));
    }

    /// <summary>Deletes the only pump-mode span, as a person does.</summary>
    private async Task DeleteOnlySuspensionAsync()
    {
        var span = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Single();
        _context.ActingAs(_audit);
        await _spans.DeleteStateSpanAsync(span.Id!, WriteOrigin.Live);
    }

    private static (string? Id, DateTime Start, DateTime? End)[] CutAndReopened =>
    [
        ("pump-suspended-tx:suspend", Now, Now.AddMinutes(40)),
        ("pump-suspended-tx:suspend-again", Now.AddMinutes(50), Now.AddMinutes(60)),
    ];

    /// <summary>A suspension from now that a resume ended an hour on, then a suspend dated ten minutes before that resume.</summary>
    private async Task StoreSuspensionPastARepeatedSuspendAsync()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(60)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("resume", "Pump Resume", Now.AddMinutes(60)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(70)));
        await DecomposeAsync(PumpEvent("suspend-again", "Pump Suspend", Now.AddMinutes(50)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(80)));
    }

    /// <summary>A suspension from now, then one from an hour on that the store ends it at, ended half an hour later.</summary>
    private async Task StoreSuspensionTheStoreEndsAsync()
    {
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(90)));
        await DecomposeAsync(PumpEvent("next", "Pump Suspend", Now.AddMinutes(60)), PumpEvent("next-resume", "Pump Resume", Now.AddMinutes(90)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(100)));
    }

    /// <summary>
    /// A suspend arrives late, with more spans of other pump modes stored after it than the fold reads past its
    /// time, then a suspension that ended before the stored resume after the late suspend: ended by hand, or by
    /// another writer. The late suspension ends where that one starts, and does not overlap it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateSuspend_ManySpansBeforeAnEndedSuspension_EndsWhereItStarts(bool byHand)
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        for (var i = 0; i < 12; i++)
        {
            await _spans.UpsertStateSpanAsync(new StateSpan
            {
                Category = StateSpanCategory.PumpMode,
                State = (i % 2 == 0 ? PumpModeState.Automatic : PumpModeState.Manual).ToString(),
                StartTimestamp = Now.AddMinutes(5 + (10 * i)),
                EndTimestamp = Now.AddMinutes(15 + (10 * i)),
                Source = "other",
                OriginalId = $"mode-{i}",
            }, WriteOrigin.Live);
        }
        var ended = await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = Now.AddMinutes(150),
            EndTimestamp = byHand ? null : Now.AddMinutes(160),
            Source = "other",
            OriginalId = "other-suspension",
        }, WriteOrigin.Live);
        if (byHand)
        {
            ended.EndTimestamp = Now.AddMinutes(160);
            (await _spans.UpdateStateSpanAsync(ended.Id!, ended, WriteOrigin.Live)).Should().NotBeNull();
        }
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(3)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(4)));

        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(150)),
            ("other-suspension", Now.AddMinutes(150), (DateTime?)Now.AddMinutes(160)),
        ]);
    }

    /// <summary>
    /// Two late suspends in one upload each end at the stored resume after them, and each span arrives when the
    /// upload did.
    /// </summary>
    [Fact]
    public async Task TwoLateSuspendsInOneUpload_EachEndAtTheStoredResumeAfterIt()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(1)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await DecomposeAsync(PumpEvent("resume-later", "Pump Resume", Now.AddHours(3)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(4)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now), PumpEvent("later", "Pump Suspend", Now.AddHours(2)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1)),
            ("pump-suspended-tx:later", Now.AddHours(2), (DateTime?)Now.AddHours(3)),
        ]);
        (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Select(s => s.CreatedAt).Should().AllBeEquivalentTo(Now.AddHours(4));
    }

    /// <summary>
    /// A stored resume folded again after a late suspend ends a suspension another writer stored after the
    /// resume, and the late suspend owns that change.
    /// </summary>
    [Fact]
    public async Task AStoredResumeFoldedAgain_EndsAnOpenSuspension_OwnedByTheLateEvent()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(1)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = Now.AddMinutes(30),
            Source = "other",
            OriginalId = "other-suspension",
        }, WriteOrigin.Live);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));

        var result = await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(30)),
            ("other-suspension", Now.AddMinutes(30), (DateTime?)Now.AddHours(1)),
        ]);
        var suspend = result.CreatedRecords.OfType<V4Models.DeviceEvent>().Single();
        result.SpanOwners.Where(o => o.Key.OriginalId == "other-suspension").Select(o => o.Value).Distinct()
            .Should().Equal(suspend.CorrelationId!.Value);
    }

    /// <summary>
    /// A late suspend arrives after its resume and a later suspension that is still open: the resume ends it,
    /// before the store would end it at the later one. The resume sent again writes nothing, and does not open
    /// the later suspension again.
    /// </summary>
    [Fact]
    public async Task ALateSuspendBeforeAStoredResume_WithASuspensionOpenAfterIt_EndsAtTheResume()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(1)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));
        await DecomposeAsync(PumpEvent("next", "Pump Suspend", Now.AddHours(2)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));

        var stored = await SuspensionsAsync();
        stored.Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(1)),
            ("pump-suspended-tx:next", Now.AddHours(2), (DateTime?)null),
        ]);

        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(4)));
        WrittenSpans(await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(1)))).Should().BeEmpty();
        (await SuspensionsAsync()).Should().Equal(stored);
    }

    /// <summary>
    /// A suspend arrives late, with more spans of other pump modes stored after it than the fold reads past its
    /// time, then a suspension another writer stored, which the resume after the late suspend ended. The fold
    /// reads the spans that resume ended, so it finds the end the resume gave, and the store ends the late
    /// suspension where the other one starts.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_ManySpansBeforeTheStoredResumeAfterIt_EndsWhereTheSuspensionThatResumeEndedStarts()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        for (var i = 0; i < 12; i++)
        {
            await _spans.UpsertStateSpanAsync(new StateSpan
            {
                Category = StateSpanCategory.PumpMode,
                State = (i % 2 == 0 ? PumpModeState.Automatic : PumpModeState.Manual).ToString(),
                StartTimestamp = Now.AddMinutes(5 + (10 * i)),
                EndTimestamp = Now.AddMinutes(15 + (10 * i)),
                Source = "other",
                OriginalId = $"mode-{i}",
            }, WriteOrigin.Live);
        }
        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = Now.AddMinutes(150),
            Source = "other",
            OriginalId = "other-suspension",
        }, WriteOrigin.Live);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await DecomposeAsync(PumpEvent("resume", "Pump Resume", Now.AddHours(3)));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(4)));

        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddMinutes(150)),
            ("other-suspension", Now.AddMinutes(150), (DateTime?)Now.AddHours(3)),
        ]);
    }

    /// <summary>
    /// A suspend arrives late, before a stored suspend whose span a person deleted. That suspend opened nothing that
    /// is still stored, so it is not folded again and nothing tries to write its span back. Nothing stored ends the
    /// late suspension.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_BeforeAStoredSuspendWhoseSpanWasDeleted_DoesNotFoldThatSuspendAgain()
    {
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(PumpEvent("deleted", "Pump Suspend", Now.AddHours(1)));
        var deleted = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Single();
        await _spans.DeleteStateSpanAsync(deleted.Id!, WriteOrigin.Live);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(2)));

        var result = await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now));

        result.SkippedDeleted.Should().Be(0);
        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)null)]);
    }

    /// <summary>
    /// A suspend arrives late, before a stored resume with more spans of other pump modes between them than the
    /// fold reads past the suspend's time. The fold reads the spans the resume ended, not every span up to it.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_BeforeAStoredResumeFarAfterIt_DoesNotReadTheSpansBetween()
    {
        var read = new List<string?>();
        var decomposer = TreatmentDecomposerDoubles.Stored(
            _factory, _dedup, _audit,
            stateSpans: RecordingSpanReads.Over(new StateSpanService(_spans, NullLogger<StateSpanService>.Instance), read),
            time: _clock);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        for (var i = 0; i <= 10; i++)
        {
            await _spans.UpsertStateSpanAsync(new StateSpan
            {
                Category = StateSpanCategory.PumpMode,
                State = (i % 2 == 0 ? PumpModeState.Automatic : PumpModeState.Manual).ToString(),
                StartTimestamp = Now.AddMinutes(5 + (10 * i)),
                EndTimestamp = Now.AddMinutes(15 + (10 * i)),
                Source = "other",
                OriginalId = $"mode-{i}",
            }, WriteOrigin.Live);
        }
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await decomposer.DecomposeBatchAsync(
            [PumpEvent("resume", "Pump Resume", Now.AddHours(3))], WriteOrigin.Live, default, new TreatmentDecomposition());
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(4)));
        read.Clear();

        await decomposer.DecomposeBatchAsync(
            [PumpEvent("suspend", "Pump Suspend", Now)], WriteOrigin.Live, default, new TreatmentDecomposition());

        read.Should().NotContain("mode-10");
        (await SuspensionsAsync()).Should().Equal([("pump-suspended-tx:suspend", Now, (DateTime?)Now.AddHours(3))]);
    }

    /// <summary>
    /// A suspend arrives while a suspension dated a day ahead is open: the suspend overtakes it, so the ahead one
    /// ends at its own start and the new one stays open.
    /// </summary>
    [Fact]
    public async Task ASuspend_WhileASuspensionDatedADayAheadIsOpen_EndsThatOneAtItsOwnStart_AndStaysOpen()
    {
        await DecomposeAsync(PumpEvent("ahead", "Pump Suspend", Ahead));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddMinutes(5)));

        await DecomposeAsync(PumpEvent("suspend", "Pump Suspend", Now.AddMinutes(5)));

        (await SuspensionsAsync()).Should().BeEquivalentTo(
        [
            ("pump-suspended-tx:ahead", Ahead, (DateTime?)Ahead),
            ("pump-suspended-tx:suspend", Now.AddMinutes(5), (DateTime?)null),
        ]);
    }

    /// <summary>The stored events a batch folds again are read in one query, however many events the batch holds.</summary>
    [Fact]
    public async Task ABatchOfLateEvents_ReadsTheStoredEventsOnce()
    {
        var reads = new List<string>();
        var decomposer = TreatmentDecomposerDoubles.Stored(
            _factory, _dedup, _audit,
            stateSpans: new StateSpanService(_spans, NullLogger<StateSpanService>.Instance),
            time: _clock,
            deviceEvents: RecordingDeviceEvents.Over(
                new DeviceEventRepository(_factory, _dedup, _audit, NullLogger<DeviceEventRepository>.Instance), reads));
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await decomposer.DecomposeBatchAsync(
            [PumpEvent("resume", "Pump Resume", Now.AddHours(1))], WriteOrigin.Live, default, new TreatmentDecomposition());
        reads.Clear();

        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await decomposer.DecomposeBatchAsync(
            [
                PumpEvent("suspend", "Pump Suspend", Now),
                PumpEvent("later", "Pump Suspend", Now.AddHours(2)),
                PumpEvent("later-resume", "Pump Resume", Now.AddHours(3)),
            ],
            WriteOrigin.Live, default, new TreatmentDecomposition());

        reads.Should().Equal(nameof(IDeviceEventRepository.GetKeyedTimelineAsync));
    }

    /// <summary>A device-event store that records each read of the stored suspends and resumes.</summary>
    public class RecordingDeviceEvents : DispatchProxy
    {
        private IDeviceEventRepository _inner = null!;
        private List<string> _reads = null!;

        public static IDeviceEventRepository Over(IDeviceEventRepository inner, List<string> reads)
        {
            var proxy = Create<IDeviceEventRepository, RecordingDeviceEvents>();
            var recording = (RecordingDeviceEvents)(object)proxy;
            recording._inner = inner;
            recording._reads = reads;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IDeviceEventRepository.GetKeyedTimelineAsync))
                _reads.Add(targetMethod.Name);
            return targetMethod.Invoke(_inner, args);
        }
    }

    /// <summary>A span service that records the original id of every span each read returns.</summary>
    public class RecordingSpanReads : DispatchProxy
    {
        private IStateSpanService _inner = null!;
        private List<string?> _read = null!;

        public static IStateSpanService Over(IStateSpanService inner, List<string?> read)
        {
            var proxy = Create<IStateSpanService, RecordingSpanReads>();
            var recording = (RecordingSpanReads)(object)proxy;
            recording._inner = inner;
            recording._read = read;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(_inner, args);
            return result is Task<IReadOnlyList<StateSpan>> read ? RecordAsync(read) : result;
        }

        private async Task<IReadOnlyList<StateSpan>> RecordAsync(Task<IReadOnlyList<StateSpan>> read)
        {
            var spans = await read;
            _read.AddRange(spans.Select(s => s.OriginalId));
            return spans;
        }
    }

    /// <summary>
    /// Stores a resume, then the suspend dated before it, arriving late: on its own, or with a later suspension
    /// and its resume. Returns the events in the order sent.
    /// </summary>
    private async Task<Treatment[]> StoreResumeBeforeItsSuspendAsync(bool oneBatch)
    {
        var resume = PumpEvent("resume", "Pump Resume", Now.AddHours(1));
        var suspend = PumpEvent("suspend", "Pump Suspend", Now);
        Treatment[] later = oneBatch
            ? [PumpEvent("later", "Pump Suspend", Now.AddHours(2)), PumpEvent("later-resume", "Pump Resume", Now.AddHours(3))]
            : [];
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(1)));
        await DecomposeAsync(resume);
        _clock.SetUtcNow(new DateTimeOffset(Now.AddHours(3)));
        await DecomposeAsync([suspend, .. later]);
        return [resume, suspend, .. later];
    }

    /// <summary>
    /// Stores a suspension ended at its own start, as the fold leaves one dated ahead that a later transition
    /// overtook, written apart from the fold so that no stored event is folded again after a batch before it.
    /// </summary>
    private async Task StoreSuspensionEndedAtItsOwnStartAsync(DateTime at)
    {
        _clock.SetUtcNow(new DateTimeOffset(at));
        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = at,
            EndTimestamp = at,
            OriginalId = "pump-suspended-tx:between",
        }, WriteOrigin.Live);
    }

    private static Treatment PumpEvent(string id, string eventType, DateTime at) =>
        new() { Id = id, EventType = eventType, Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds() };

    private Task<TreatmentDecomposition> DecomposeAsync(params Treatment[] treatments) =>
        _decomposer.DecomposeBatchAsync([.. treatments], WriteOrigin.Live, default, new TreatmentDecomposition());

    private static IEnumerable<StateSpan> WrittenSpans(TreatmentDecomposition result) =>
        result.CreatedRecords.Concat(result.UpdatedRecords).Concat(result.UnchangedRecords).OfType<StateSpan>();

    private void VerifyWarnings(Times times) =>
        _logger.Verify(
            l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);

    private async Task<List<(string? Id, DateTime Start, DateTime? End)>> SuspensionsAsync() =>
        [.. (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Where(s => s.State == PumpModeState.Suspended.ToString())
            .Select(s => (s.OriginalId, s.StartTimestamp, s.EndTimestamp))];
}
