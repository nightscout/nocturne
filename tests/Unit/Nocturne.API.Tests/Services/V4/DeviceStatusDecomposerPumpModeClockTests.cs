using System.Globalization;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The device-status pump-mode folds through the real store, whose clock stamps when each snapshot and
/// span arrived (<see cref="PumpModeSpanClock"/>). A span or transition dated beyond the clock bound when
/// it arrived is ahead; a pump whose clock is consistently fast still ends its own spans.
/// </summary>
[Trait("Category", "Unit")]
public class DeviceStatusDecomposerPumpModeClockTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime T = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime DayAhead = T.AddDays(1);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(T.AddDays(-1)));
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly IAuditContext _audit = new AuditContext { IsSystem = true };
    private readonly StateSpanRepository _spans;
    private readonly PumpSnapshotRepository _pumps;
    private readonly DeviceStatusDecomposer _decomposer;
    private readonly List<(int Following, IReadOnlyList<StateSpan> Read)> _pumpModeReads = [];
    private readonly List<(string Name, object?[]? Args)> _spanCalls = [];
    private readonly List<(string Name, object?[]? Args)> _pumpCalls = [];

    public DeviceStatusDecomposerPumpModeClockTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId).WithClock(_clock);
        _context = _db.CreateContext();
        var contexts = new TestNocturneDbContextFactory(_context);
        _spans = new StateSpanRepository(contexts, Mock.Of<IDuplicateLinker>(), _audit, NullLogger<StateSpanRepository>.Instance);
        _pumps = new PumpSnapshotRepository(contexts, _audit, NullLogger<PumpSnapshotRepository>.Instance);
        _decomposer = DeviceStatusDecomposerDoubles.Stored(
            contexts, _audit,
            stateSpans: RecordingSpans.Over(new StateSpanService(_spans, NullLogger<StateSpanService>.Instance), _pumpModeReads, _spanCalls),
            time: _clock,
            pump: RecordingCalls<IPumpSnapshotRepository>.Over(_pumps, _pumpCalls));
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A suspension dated a day ahead of the clock does not stop a real one from opening its span: the
    /// real suspension ends it at its own start, and a later resume ends the real one.
    /// </summary>
    [Fact]
    public async Task ASuspensionDatedADayAhead_EndsAtItsOwnStart_AndARealSuspensionOpensAndResumes()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T.AddMinutes(-30), Suspension("ahead", DayAhead, suspended: true));

        await FoldAsync(T, Suspension("real-suspend", T, suspended: true));
        (await SpansAsync(PumpModeState.Suspended)).Should().BeEquivalentTo(
            [(DayAhead, (DateTime?)DayAhead), (T, (DateTime?)null)]);

        await FoldAsync(T.AddHours(1), Suspension("real-resume", T.AddHours(1), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().BeEquivalentTo(
            [(DayAhead, (DateTime?)DayAhead), (T, (DateTime?)T.AddHours(1))]);
    }

    /// <summary>
    /// The store ended the real suspension at the start of one dated a day ahead. The resume ends that
    /// one at its own start, after which it ends nothing, so the real one ends at the resume.
    /// </summary>
    [Fact]
    public async Task AResume_EndsTheRealSuspensionAndOneDatedADayAheadAtItsOwnStart()
    {
        await FoldAsync(T.AddHours(-2), Suspension("before", T.AddHours(-2), suspended: false));
        await FoldAsync(T.AddHours(-1), Suspension("suspend", T.AddHours(-1), suspended: true));
        await StoreSpanAsync(T.AddMinutes(-30), "ahead", PumpModeState.Suspended, DayAhead);

        await FoldAsync(T, Suspension("resume", T, suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().BeEquivalentTo(
            [(T.AddHours(-1), (DateTime?)T), (DayAhead, (DateTime?)DayAhead)]);
    }

    /// <summary>
    /// A resume dated a day ahead ends the real suspension when it arrived, not at a future time.
    /// </summary>
    [Fact]
    public async Task AResumeDatedADayAhead_EndsTheRealSuspensionWhenItArrived()
    {
        await FoldAsync(T.AddHours(-2), Suspension("before", T.AddHours(-2), suspended: false));
        await FoldAsync(T.AddHours(-1), Suspension("suspend", T.AddHours(-1), suspended: true));

        await FoldAsync(T, Suspension("resume-ahead", DayAhead, suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddHours(-1), (DateTime?)T)]);
    }

    /// <summary>
    /// A suspension seen by two snapshots, then a resume whose pump clock is a day ahead, arriving below the
    /// millisecond.
    /// The resume ends the suspension at its arrival as the store keeps it, and decomposed again it finds that
    /// end, so it backfills no suspension from the second snapshot.
    /// </summary>
    [Fact]
    public async Task AResumeDatedADayAheadArrivingBelowTheMillisecond_DecomposedAgain_BackfillsNoSuspension()
    {
        var arrived = T.AddTicks(1_234_567);
        await FoldAsync(T.AddHours(-2), Suspension("before", T.AddHours(-2), suspended: false));
        await FoldAsync(T.AddHours(-1), Suspension("suspend", T.AddHours(-1), suspended: true));
        await FoldAsync(T.AddMinutes(-30), Suspension("still", T.AddMinutes(-30), suspended: true));
        await FoldAsync(arrived, Suspension("resume-ahead", T, suspended: false, clock: DayAhead));
        var ended = (T.AddHours(-1), (DateTime?)RecordTime.AtMillisecond(arrived));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([ended]);

        await FoldAsync(T.AddHours(2), Suspension("resume-ahead", T, suspended: false, clock: DayAhead));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([ended]);
    }

    /// <summary>
    /// A suspension seen by two snapshots, then a resume sent a day ahead, arriving below the millisecond,
    /// which ends the suspension at its arrival as the store keeps it. Decomposed again on its own, it finds
    /// that end, a day before its own time, so it backfills no suspension from the second snapshot and
    /// writes no span.
    /// </summary>
    [Fact]
    public async Task AResumeSentADayAhead_DecomposedAgainOnItsOwn_BackfillsNothingAndChangesNothing()
    {
        var arrived = T.AddTicks(1_234_567);
        await FoldAsync(T.AddHours(-2), Suspension("before", T.AddHours(-2), suspended: false));
        await FoldAsync(T.AddHours(-1), Suspension("suspend", T.AddHours(-1), suspended: true));
        await FoldAsync(T.AddMinutes(-30), Suspension("still", T.AddMinutes(-30), suspended: true));
        await FoldAsync(arrived, Suspension("resume-ahead", DayAhead, suspended: false));
        var ended = (T.AddHours(-1), (DateTime?)RecordTime.AtMillisecond(arrived));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([ended]);

        var again = await FoldAsync(T.AddHours(2), Suspension("resume-ahead", DayAhead, suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([ended]);
        again.CreatedRecords.Concat(again.UpdatedRecords).Concat(again.UnchangedRecords).OfType<StateSpan>()
            .Should().BeEmpty();
    }

    /// <summary>A resume dated a day ahead backfills a suspension that ends when it arrived, not at a future time.</summary>
    [Fact]
    public async Task AResumeDatedADayAhead_BackfillsASuspensionEndingWhenItArrived()
    {
        await StoreSnapshotAsync(T.AddHours(-1), "suspended", T.AddHours(-1), clock: null);

        await FoldAsync(T, Suspension("resume-ahead", DayAhead, suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddHours(-1), (DateTime?)T)]);
    }

    /// <summary>
    /// A pump clock set an hour forward during a suspension (a daylight saving change on the pump) dates
    /// the resume ahead. The suspension ends when the resume arrived.
    /// </summary>
    [Fact]
    public async Task APumpClockSetForwardDuringASuspension_EndsItWhenTheResumeArrived()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1)));
        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T));
        await FoldAsync(T.AddMinutes(90), Suspension("resume", T.AddMinutes(90), suspended: false, clock: T.AddMinutes(150)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T, (DateTime?)T.AddMinutes(90))]);
    }

    /// <summary>
    /// A pump clock set an hour back during a suspension dates the resume before the suspension started. The
    /// uploader dated the resume after the status that opened the suspension, so the suspension ends when the
    /// uploader dated the resume, not when it arrived. Decomposed again, the resume writes nothing.
    /// </summary>
    [Fact]
    public async Task APumpClockSetBackDuringASuspension_EndsItWhenTheUploaderDatedTheResume()
    {
        var arrived = T.AddMinutes(30).AddTicks(1_234_567);
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1)));
        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T));
        await FoldAsync(arrived, Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(-30)));
        var ended = (T, (DateTime?)T.AddMinutes(30));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([ended]);

        var again = await FoldAsync(T.AddHours(2), Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(-30)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([ended]);
        again.CreatedRecords.Concat(again.UpdatedRecords).Concat(again.UnchangedRecords).OfType<StateSpan>()
            .Should().BeEmpty();
    }

    [Fact]
    public async Task APumpClockSetBackIntoAnEarlierSuspension_TheResumeCutsOnlyTheOneItEnds()
    {
        await FoldAsync(T.AddHours(-2), Suspension("before", T.AddHours(-2), suspended: false, clock: T.AddHours(-2)));
        await FoldAsync(T.AddHours(-1), Suspension("suspend-1", T.AddHours(-1), suspended: true, clock: T.AddHours(-1)));
        await FoldAsync(T.AddMinutes(-15), Suspension("resume-1", T.AddMinutes(-15), suspended: false, clock: T.AddMinutes(-15)));
        await FoldAsync(T, Suspension("suspend-2", T, suspended: true, clock: T));
        await FoldAsync(T.AddMinutes(10), Suspension("resume-2", T.AddMinutes(10), suspended: false, clock: T.AddMinutes(-50)));

        (await SpansAsync(PumpModeState.Suspended)).Should().BeEquivalentTo(
            [(T.AddHours(-1), (DateTime?)T.AddMinutes(-15)), (T, (DateTime?)T.AddMinutes(10))]);
    }

    [Fact]
    public async Task ASuspensionAPersonEnded_KeepsThatEnd_WhenThePumpSaysLaterThatItDelivers()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));
        await EndByHandAsync(T, T.AddMinutes(20));

        await FoldAsync(T.AddHours(1), Suspension("resume", T.AddHours(1), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T, (DateTime?)T.AddMinutes(20))]);
    }

    /// <summary>
    /// An uploader whose clock runs an hour behind, and a pump clock set an hour back during a suspension. The
    /// uploader dates the resume before the suspension started, so that time would end it at its own start;
    /// it ends when the resume arrived instead. Decomposed again, the resume writes nothing.
    /// </summary>
    [Fact]
    public async Task AnUploaderBehind_APumpClockSetBackDuringASuspension_EndsItWhenTheResumeArrived()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-2), suspended: false, clock: T.AddHours(-1)));
        await FoldAsync(T, Suspension("suspend", T.AddHours(-1), suspended: true, clock: T));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(-30), suspended: false, clock: T.AddMinutes(-30)));
        List<(DateTime, DateTime?)> expected = [(T, T.AddMinutes(30))];

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);

        WritesNoSpan(await FoldAsync(T.AddHours(2), Suspension("resume", T.AddMinutes(-30), suspended: false, clock: T.AddMinutes(-30))));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
    }

    /// <summary>
    /// A suspension seen by two statuses, with the pump clock set an hour back before the second. The resume
    /// is dated before the suspension started and follows the second status, not the one that opened the
    /// suspension, but it was still dated after that one, so the suspension ends when the uploader dated it.
    /// Decomposed again, the resume finds that end and backfills no suspension from the second status.
    /// </summary>
    [Fact]
    public async Task APumpClockSetBackDuringASuspensionSeenTwice_EndsItWhenTheUploaderDatedTheResume()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1)));
        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T));
        await FoldAsync(T.AddMinutes(10), Suspension("still", T.AddMinutes(10), suspended: true, clock: T.AddMinutes(-50)));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(-30)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T, (DateTime?)T.AddMinutes(30))]);

        var again = await FoldAsync(T.AddHours(2), Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(-30)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T, (DateTime?)T.AddMinutes(30))]);
        again.CreatedRecords.Concat(again.UpdatedRecords).Concat(again.UnchangedRecords).OfType<StateSpan>()
            .Should().BeEmpty();
    }

    /// <summary>
    /// A pump 10 minutes fast suspends, its clock is then corrected, and a connector delivers the resume half
    /// an hour late. The resume was sent after the suspend but the suspension is ahead of it, so it ends at its
    /// own start, as a span ahead of its transition does, not at the resume's late arrival.
    /// </summary>
    [Fact]
    public async Task AFastPumpCorrectedDuringASuspension_AResumeDeliveredLate_EndsItAtItsOwnStart()
    {
        var fast = TimeSpan.FromMinutes(10);
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1) + fast));
        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T + fast));

        await FoldAsync(T.AddMinutes(35), Suspension("resume", T.AddMinutes(5), suspended: false, clock: T.AddMinutes(5)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T + fast, (DateTime?)(T + fast))]);
    }

    /// <summary>
    /// A pump an hour fast suspends and resumes, the resume arriving three hours late. Its clock is corrected
    /// in between, and a later suspension opens. The late resume is dated after that suspension started, but
    /// it was sent before the status that opened it, so it leaves that suspension open.
    /// </summary>
    [Fact]
    public async Task AResumeSentBeforeALaterSuspension_DatedAfterItStarted_LeavesItOpen()
    {
        var fast = TimeSpan.FromHours(1);
        var old = T.AddMinutes(-30);
        await FoldAsync(T.AddHours(-3), Suspension("before", T.AddHours(-3), suspended: false, clock: T.AddHours(-3) + fast));
        await FoldAsync(T.AddHours(-2), Suspension("earlier", T.AddHours(-2), suspended: true, clock: T.AddHours(-2) + fast));
        await FoldAsync(T.AddMinutes(-20), Suspension("corrected", T.AddMinutes(-20), suspended: false, clock: T.AddMinutes(-20)));
        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T));

        await FoldAsync(T.AddHours(3), Suspension("resume-late", old, suspended: false, clock: old + fast));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddHours(-1), (DateTime?)T.AddMinutes(-20)), (T, (DateTime?)null)]);
    }

    /// <summary>
    /// An older resume dated inside a suspension that has already ended arrives three hours late, dated before
    /// a later suspension. The pump was delivering from the resume, so the earlier suspension ends there. It was
    /// sent before the status that opened the later suspension, so that one stays open.
    /// </summary>
    [Fact]
    public async Task AnOldResumeArrivingLate_LeavesALaterSuspensionOpen()
    {
        await FoldAsync(T.AddHours(-3), Suspension("before", T.AddHours(-3), suspended: false));
        await FoldAsync(T.AddHours(-2), Suspension("earlier", T.AddHours(-2), suspended: true));
        await FoldAsync(T.AddMinutes(-90), Suspension("earlier-resume", T.AddMinutes(-90), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));

        await FoldAsync(T.AddHours(3), Suspension("resume-late", T.AddMinutes(-100), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddHours(-2), (DateTime?)T.AddMinutes(-100)), (T, (DateTime?)null)]);
    }

    /// <summary>
    /// A pump about the clock tolerance fast: its suspend arrived 4 minutes ahead, within the bound, and its
    /// resume 6 minutes ahead, beyond it. Their leads agree within the tolerance, so they read one clock and
    /// the resume ends the suspension at its own time.
    /// </summary>
    [Fact]
    public async Task APumpNearTheClockTolerance_ItsResumeEndsTheSuspensionAtItsOwnTime()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1).AddMinutes(4)));
        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T.AddMinutes(4)));
        await FoldAsync(T.AddMinutes(90), Suspension("resume", T.AddMinutes(90), suspended: false, clock: T.AddMinutes(96)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddMinutes(4), (DateTime?)T.AddMinutes(96))]);
    }

    /// <summary>
    /// A pump 10 minutes fast suspends, then sends a resume dated a day ahead. The two leads disagree, so
    /// the resume is ahead of the suspension and ends it when the resume arrived, not a day past the present.
    /// </summary>
    [Fact]
    public async Task AFastPump_AResumeDatedADayAhead_EndsTheSuspensionWhenItArrived()
    {
        var fast = TimeSpan.FromMinutes(10);
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1) + fast));
        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T + fast));

        await FoldAsync(T.AddMinutes(20), Suspension("resume-ahead", T.AddMinutes(20), suspended: false, clock: DayAhead.AddMinutes(30)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T + fast, (DateTime?)T.AddMinutes(20))]);
    }

    /// <summary>
    /// A suspension dated a day ahead is stored, then a pump 10 minutes fast suspends and resumes. The real
    /// suspend is ahead of the bound too, but not of the day-ahead span, so it ends that span at its own
    /// start and opens its own, which its resume ends.
    /// </summary>
    [Fact]
    public async Task AFastPump_ASuspensionDatedADayAhead_EndsAtItsOwnStart_AndTheRealSuspensionOpensAndResumes()
    {
        var fast = TimeSpan.FromMinutes(10);
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1) + fast));
        await FoldAsync(T.AddMinutes(-30), Suspension("ahead", DayAhead, suspended: true));

        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T + fast));
        await FoldAsync(T.AddMinutes(90), Suspension("resume", T.AddMinutes(90), suspended: false, clock: T.AddMinutes(90) + fast));

        (await SpansAsync(PumpModeState.Suspended)).Should().BeEquivalentTo(
            [(DayAhead, (DateTime?)DayAhead), (T + fast, (DateTime?)(T.AddMinutes(90) + fast))]);
    }

    /// <summary>
    /// A resume backfills no suspension from a prior snapshot whose pump clock was a day ahead: the
    /// span would only end at its own start.
    /// </summary>
    [Fact]
    public async Task AResume_BackfillsNoSuspensionFromAPriorDatedADayAhead()
    {
        await StoreSnapshotAsync(T.AddHours(-1), "suspended-ahead", T.AddHours(-1), clock: DayAhead);

        await FoldAsync(T, Suspension("resume", T, suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().BeEmpty();
    }

    /// <summary>
    /// A mode dated a day ahead ends the real mode when it arrived, not at a future time. The next real
    /// transition ends the ahead span at its own start, so it does not block the mode it opens.
    /// </summary>
    [Fact]
    public async Task APumpModeTransitionDatedADayAhead_EndsTheRealModeWhenItArrived()
    {
        await FoldAsync(T.AddHours(-1), Mode("auto", T.AddHours(-1), PumpModeState.Automatic));

        await FoldAsync(T, Mode("manual-ahead", DayAhead, PumpModeState.Manual));
        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("Automatic", T.AddHours(-1), (DateTime?)T),
            ("Manual", DayAhead, (DateTime?)null),
        ]);

        await FoldAsync(T.AddMinutes(10), Mode("manual", T.AddMinutes(10), PumpModeState.Manual));
        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("Automatic", T.AddHours(-1), (DateTime?)T),
            ("Manual", DayAhead, (DateTime?)DayAhead),
            ("Manual", T.AddMinutes(10), (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A pump clock set an hour forward while in Automatic dates the switch to Manual ahead. Automatic ends
    /// when the switch arrived, and Manual opens at the pump's time.
    /// </summary>
    [Fact]
    public async Task APumpClockSetForwardDuringAMode_EndsItWhenTheNextModeArrived()
    {
        await FoldAsync(T.AddHours(-1), Mode("auto", T.AddHours(-1), PumpModeState.Automatic, clock: T.AddHours(-1)));
        await FoldAsync(T, Mode("manual", T, PumpModeState.Manual, clock: T.AddHours(1)));

        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("Automatic", T.AddHours(-1), (DateTime?)T),
            ("Manual", T.AddHours(1), (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A pump clock set an hour back while in Automatic dates the switch to Manual before Automatic started.
    /// The switch was dated after the status that opened Automatic, so Automatic ends when the uploader dated
    /// the switch, not when it arrived, and Manual opens there, not at the pump's time, so the two modes do not
    /// overlap. Decomposed again, the switch writes nothing.
    /// </summary>
    [Fact]
    public async Task APumpClockSetBackDuringAMode_EndsItWhenTheUploaderDatedTheNextMode_AndOpensTheNextThere()
    {
        var arrived = T.AddMinutes(30).AddTicks(1_234_567);
        var switched = T.AddMinutes(30);
        await FoldAsync(T.AddHours(-1), Mode("manual", T.AddHours(-1), PumpModeState.Manual, clock: T.AddHours(-1)));
        await FoldAsync(T, Mode("auto", T, PumpModeState.Automatic, clock: T));
        await FoldAsync(arrived, Mode("manual-back", T.AddMinutes(30), PumpModeState.Manual, clock: T.AddMinutes(-30)));
        List<(string?, DateTime, DateTime?)> expected =
        [
            ("Manual", T.AddHours(-1), T),
            ("Automatic", T, switched),
            ("Manual", switched, null),
        ];

        (await ModeSpansAsync()).Should().BeEquivalentTo(expected);

        var again = await FoldAsync(T.AddHours(2), Mode("manual-back", T.AddMinutes(30), PumpModeState.Manual, clock: T.AddMinutes(-30)));

        (await ModeSpansAsync()).Should().BeEquivalentTo(expected);
        again.CreatedRecords.Concat(again.UpdatedRecords).OfType<StateSpan>().Should().BeEmpty();
    }

    /// <summary>
    /// A pump clock set an hour back during a suspension, and the pump suspends again after its resume, still
    /// dated by the set-back clock, so before the suspension the resume ended. The second suspension opens
    /// when the uploader dated it, not at the pump's time, so it is open at the end, sent one status at a time
    /// or in one batch. Decomposed again, nothing is written.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APumpClockSetBack_TheNextSuspensionOpensWhenTheUploaderDatedIt(bool oneBatch)
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1)));
        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T));
        DeviceStatus[] after =
        [
            Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(-30)),
            Suspension("suspend-again", T.AddMinutes(45), suspended: true, clock: T.AddMinutes(-15)),
        ];
        if (oneBatch)
            await FoldAsync(T.AddMinutes(50), after);
        else
        {
            await FoldAsync(T.AddMinutes(30), after[0]);
            await FoldAsync(T.AddMinutes(45), after[1]);
        }
        List<(DateTime, DateTime?)> expected = [(T, T.AddMinutes(30)), (T.AddMinutes(45), null)];

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);

        WritesNoSpan(await FoldAsync(T.AddHours(2), after));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
    }

    /// <summary>
    /// A pump clock set an hour back while in Automatic, then two switches, to Manual and back, each dated by
    /// the set-back clock. Each mode starts when the uploader dated its switch, so Manual keeps its own
    /// period and Automatic is open at the end, sent one status at a time or in one batch. Decomposed again,
    /// nothing is written.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APumpClockSetBack_TwoModeSwitches_EachOpensWhenTheUploaderDatedIt(bool oneBatch)
    {
        await FoldAsync(T.AddHours(-1), Mode("manual", T.AddHours(-1), PumpModeState.Manual, clock: T.AddHours(-1)));
        await FoldAsync(T, Mode("auto", T, PumpModeState.Automatic, clock: T));
        DeviceStatus[] after =
        [
            Mode("manual-back", T.AddMinutes(30), PumpModeState.Manual, clock: T.AddMinutes(-30)),
            Mode("auto-back", T.AddMinutes(45), PumpModeState.Automatic, clock: T.AddMinutes(-15)),
        ];
        if (oneBatch)
            await FoldAsync(T.AddMinutes(50), after);
        else
        {
            await FoldAsync(T.AddMinutes(30), after[0]);
            await FoldAsync(T.AddMinutes(45), after[1]);
        }
        List<(string?, DateTime, DateTime?)> expected =
        [
            ("Manual", T.AddHours(-1), T),
            ("Automatic", T, T.AddMinutes(30)),
            ("Manual", T.AddMinutes(30), T.AddMinutes(45)),
            ("Automatic", T.AddMinutes(45), null),
        ];

        (await ModeSpansAsync()).Should().BeEquivalentTo(expected);

        WritesNoSpan(await FoldAsync(T.AddHours(2), after));
        (await ModeSpansAsync()).Should().BeEquivalentTo(expected);
    }

    /// <summary>
    /// An uploader an hour behind, and a pump clock set an hour back during a suspension. The next suspension
    /// is dated before the first one by both clocks, but its uploader sent it after the status that opened the
    /// first, so it opens when the first ended, not before it, and stays open, sent one status at a time or in
    /// one batch. Decomposed again, nothing is written.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUploaderBehind_AndAPumpClockSetBack_TheNextSuspensionOpensWhenTheFirstEnded(bool oneBatch)
    {
        await FoldAsync(T.AddMinutes(-90), Suspension("before", T.AddMinutes(-150), suspended: false, clock: T.AddMinutes(-90)));
        DeviceStatus[] after =
        [
            Suspension("suspend", T.AddHours(-1), suspended: true, clock: T),
            Suspension("resume", T.AddMinutes(-30), suspended: false, clock: T.AddMinutes(-30)),
            Suspension("suspend-again", T.AddMinutes(-15), suspended: true, clock: T.AddMinutes(-15)),
        ];
        if (oneBatch)
            await FoldAsync(T.AddMinutes(30), after);
        else
        {
            await FoldAsync(T, after[0]);
            await FoldAsync(T.AddMinutes(30), after[1]);
            await FoldAsync(T.AddMinutes(45), after[2]);
        }
        List<(DateTime, DateTime?)> expected = [(T, T.AddMinutes(30)), (T.AddMinutes(30), null)];

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);

        WritesNoSpan(await FoldAsync(T.AddHours(2), after));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
    }

    /// <summary>
    /// The same clocks for the mode fold: an uploader an hour behind and a pump clock set an hour back in
    /// Automatic, then switches to Manual and back. Each mode opens when the one it follows ended, so the modes
    /// never overlap and Automatic is open at the end. One batch arrives at one time, so Manual there ends at
    /// its own start. Decomposed again, nothing is written.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUploaderBehind_AndAPumpClockSetBack_EachModeOpensWhenTheOneItFollowsEnded(bool oneBatch)
    {
        await FoldAsync(T.AddMinutes(-90), Mode("manual", T.AddMinutes(-150), PumpModeState.Manual, clock: T.AddMinutes(-90)));
        DeviceStatus[] after =
        [
            Mode("auto", T.AddHours(-1), PumpModeState.Automatic, clock: T),
            Mode("manual-back", T.AddMinutes(-30), PumpModeState.Manual, clock: T.AddMinutes(-30)),
            Mode("auto-back", T.AddMinutes(-15), PumpModeState.Automatic, clock: T.AddMinutes(-15)),
        ];
        if (oneBatch)
            await FoldAsync(T.AddMinutes(30), after);
        else
        {
            await FoldAsync(T, after[0]);
            await FoldAsync(T.AddMinutes(30), after[1]);
            await FoldAsync(T.AddMinutes(45), after[2]);
        }
        var manualEnd = oneBatch ? T.AddMinutes(30) : T.AddMinutes(45);
        List<(string?, DateTime, DateTime?)> expected =
        [
            ("Manual", T.AddMinutes(-90), T),
            ("Automatic", T, T.AddMinutes(30)),
            ("Manual", T.AddMinutes(30), manualEnd),
            ("Automatic", manualEnd, null),
        ];

        (await ModeSpansAsync()).Should().BeEquivalentTo(expected);

        WritesNoSpan(await FoldAsync(T.AddHours(2), after));
        (await ModeSpansAsync()).Should().BeEquivalentTo(expected);
    }

    /// <summary>
    /// The suspension that opened when the first one ended has been resumed, and ten mode spans now start
    /// between its pump time and its start. Sent again, it finds the span it opened by its key, not by its
    /// time, so it writes nothing and the suspensions keep their ends.
    /// </summary>
    [Theory]
    [InlineData("other")]
    [InlineData("openaps://test")]
    public async Task ASuspensionThatOpenedWhenTheFirstEnded_SentAgainAfterSpansStartBeforeIt_WritesNothing(string source)
    {
        await FoldAsync(T.AddMinutes(-90), Suspension("before", T.AddMinutes(-150), suspended: false, clock: T.AddMinutes(-90)));
        await FoldAsync(T, Suspension("suspend", T.AddHours(-1), suspended: true, clock: T));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(-30), suspended: false, clock: T.AddMinutes(-30)));
        var again = Suspension("suspend-again", T.AddMinutes(-15), suspended: true, clock: T.AddMinutes(-15));
        await FoldAsync(T.AddMinutes(45), again);
        await FoldAsync(T.AddMinutes(70), Suspension("resume-again", T.AddMinutes(10), suspended: false, clock: T.AddMinutes(10)));
        for (var minute = 46; minute <= 55; minute++)
            await StoreSpanAsync(T.AddMinutes(75), $"auto-{minute}", PumpModeState.Automatic, T.AddMinutes(minute - 60), source);
        List<(DateTime, DateTime?)> expected = [(T, T.AddMinutes(30)), (T.AddMinutes(30), T.AddMinutes(70))];

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);

        WritesNoSpan(await FoldAsync(T.AddMinutes(80), again));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
    }

    /// <summary>
    /// The suspension that opened when the first one ended is seen again by a status still suspended, then
    /// resumed, and ten mode spans of the pump's own source now start between the resume's pump time and the
    /// suspension's start. Sent again, the resume finds the span it ended by that end, not by its time, so it
    /// writes nothing and backfills no suspension.
    /// </summary>
    [Fact]
    public async Task AResumeOfASuspensionThatOpenedWhenTheFirstEnded_SentAgainAfterSpansStartBeforeIt_WritesNothing()
    {
        await FoldAsync(T.AddMinutes(-90), Suspension("before", T.AddMinutes(-150), suspended: false, clock: T.AddMinutes(-90)));
        await FoldAsync(T, Suspension("suspend", T.AddHours(-1), suspended: true, clock: T));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(-30), suspended: false, clock: T.AddMinutes(-30)));
        await FoldAsync(T.AddMinutes(45), Suspension("suspend-again", T.AddMinutes(-15), suspended: true, clock: T.AddMinutes(-15)));
        await FoldAsync(T.AddHours(1), Suspension("still", T, suspended: true, clock: T));
        var resume = Suspension("resume-again", T.AddMinutes(10), suspended: false, clock: T.AddMinutes(10));
        await FoldAsync(T.AddMinutes(70), resume);
        for (var minute = 11; minute <= 20; minute++)
            await StoreSpanAsync(T.AddMinutes(75), $"auto-{minute}", PumpModeState.Automatic, T.AddMinutes(minute), "openaps://test");
        List<(DateTime, DateTime?)> expected = [(T, T.AddMinutes(30)), (T.AddMinutes(30), T.AddMinutes(70))];

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);

        WritesNoSpan(await FoldAsync(T.AddMinutes(80), resume));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
    }

    /// <summary>
    /// One clock, on time: the next suspension opens at its own time, after the resume, sent one status at a
    /// time or in one batch. Decomposed again, nothing is written.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneClockOnTime_TheNextSuspensionOpensAtItsOwnTime(bool oneBatch)
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1)));
        DeviceStatus[] after =
        [
            Suspension("suspend", T, suspended: true, clock: T),
            Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(30)),
            Suspension("suspend-again", T.AddMinutes(45), suspended: true, clock: T.AddMinutes(45)),
        ];
        if (oneBatch)
            await FoldAsync(T.AddMinutes(45), after);
        else
        {
            await FoldAsync(T, after[0]);
            await FoldAsync(T.AddMinutes(30), after[1]);
            await FoldAsync(T.AddMinutes(45), after[2]);
        }
        List<(DateTime, DateTime?)> expected = [(T, T.AddMinutes(30)), (T.AddMinutes(45), null)];

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);

        WritesNoSpan(await FoldAsync(T.AddHours(2), after));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
    }

    /// <summary>
    /// After the suspension of an uploader an hour behind and a pump clock set back, an older suspension
    /// arrives late, sent before the status that opened that suspension. It opens at its own time and the
    /// store ends it where the later suspension starts. Decomposed again, nothing is written.
    /// </summary>
    [Fact]
    public async Task AnOlderSuspensionUploadedLate_SentBeforeTheSpansOpener_OpensAtItsOwnTime()
    {
        await FoldAsync(T.AddMinutes(-90), Suspension("before", T.AddMinutes(-150), suspended: false, clock: T.AddMinutes(-90)));
        await FoldAsync(T, Suspension("suspend", T.AddHours(-1), suspended: true, clock: T));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(-30), suspended: false, clock: T.AddMinutes(-30)));
        var old = Suspension("old-suspend", T.AddHours(-2), suspended: true, clock: T.AddHours(-2));

        await FoldAsync(T.AddMinutes(45), old);
        List<(DateTime, DateTime?)> expected = [(T.AddHours(-2), T), (T, T.AddMinutes(30))];

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);

        WritesNoSpan(await FoldAsync(T.AddHours(2), old));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
    }

    /// <summary>
    /// An import, in order, of statuses a year old, arriving after twelve later suspensions were stored. The
    /// imported suspensions open at their own times, the last expires a day after it starts, since the first later
    /// status comes months after it, and no later suspension moves. The fold reads the first ten spans after the import,
    /// not all twelve. Decomposed again, nothing is written.
    /// </summary>
    [Fact]
    public async Task AnImportOfYearOldStatuses_OpensAtTheirOwnTimes_AndReadsOnlyTheFirstSpansAfterIt()
    {
        var live = T.AddDays(-1);
        await FoldAsync(live.AddMinutes(-30), Suspension("live-before", live.AddMinutes(-30), suspended: false, clock: live.AddMinutes(-30)));
        for (var i = 0; i < 12; i++)
        {
            var at = live.AddHours(i);
            await FoldAsync(at, Suspension($"live-suspend-{i}", at, suspended: true, clock: at));
            await FoldAsync(at.AddMinutes(20), Suspension($"live-resume-{i}", at.AddMinutes(20), suspended: false, clock: at.AddMinutes(20)));
        }
        var later = await SpansAsync(PumpModeState.Suspended);
        var year = T.AddYears(-1);
        DeviceStatus[] import =
        [
            Suspension("old-before", year, suspended: false, clock: year),
            Suspension("old-suspend", year.AddMinutes(10), suspended: true, clock: year.AddMinutes(10)),
            Suspension("old-resume", year.AddMinutes(40), suspended: false, clock: year.AddMinutes(40)),
            Suspension("old-suspend-again", year.AddMinutes(55), suspended: true, clock: year.AddMinutes(55)),
        ];
        _pumpModeReads.Clear();

        await FoldAsync(T, import);
        List<(DateTime, DateTime?)> expected =
            [(year.AddMinutes(10), year.AddMinutes(40)), (year.AddMinutes(55), year.AddMinutes(55) + PumpSuspensionFold.Expiry), .. later];

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
        _pumpModeReads.Should().HaveCount(2, "the second looks for the suspension that expired");
        var read = _pumpModeReads[0];
        read.Following.Should().Be(PumpModeSpanClock.FollowingRead);
        read.Read.Select(s => s.StartTimestamp).Should().BeEquivalentTo(later.Take(10).Select(s => s.Start));

        WritesNoSpan(await FoldAsync(T.AddHours(2), import));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
    }

    /// <summary>
    /// A real transition ends a span of the mode it leaves at the transition, and one of that mode
    /// dated a day ahead at that one's own start.
    /// </summary>
    [Fact]
    public async Task APumpModeTransition_EndsTheModeItLeavesDatedADayAheadAtItsOwnStart()
    {
        await FoldAsync(T.AddHours(-1), Mode("auto", T.AddHours(-1), PumpModeState.Automatic));
        await StoreSpanAsync(T.AddMinutes(-30), "auto-ahead", PumpModeState.Automatic, DayAhead);

        await FoldAsync(T, Mode("manual", T, PumpModeState.Manual));

        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("Automatic", T.AddHours(-1), (DateTime?)T),
            ("Automatic", DayAhead, (DateTime?)DayAhead),
            ("Manual", T, (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A suspension that starts after a resume but within the clock bound belongs to a later
    /// transition, which the older resume does not end.
    /// </summary>
    [Fact]
    public async Task AnOutOfOrderResume_DoesNotEndALaterSuspensionWithinTheBound()
    {
        await FoldAsync(T.AddHours(-2), Suspension("before", T.AddHours(-2), suspended: false));
        await FoldAsync(T.AddHours(-1), Suspension("suspend", T.AddHours(-1), suspended: true));
        await StoreSpanAsync(T, "later", PumpModeState.Suspended, T.AddMinutes(2));

        await FoldAsync(T, Suspension("resume", T, suspended: false));

        (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Should().ContainSingle(s => s.OriginalId == "later").Which.EndTimestamp.Should().BeNull();
    }

    /// <summary>
    /// A suspension that starts after a new one but within the clock bound is still open, so the new
    /// one opens no second span.
    /// </summary>
    [Fact]
    public async Task ASuspensionWithinTheBound_StillBlocksASecondOpenSpan()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await StoreSpanAsync(T, "later", PumpModeState.Suspended, T.AddMinutes(2));

        await FoldAsync(T, Suspension("suspend", T, suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddMinutes(2), (DateTime?)null)]);
    }

    /// <summary>
    /// A mode span that starts after a transition but within the clock bound belongs to a later one,
    /// which the older transition does not end. The mode the older transition opens before it is on its
    /// line, so the store ends it where the later one starts.
    /// </summary>
    [Fact]
    public async Task AnOutOfOrderPumpModeTransition_DoesNotEndALaterModeWithinTheBound()
    {
        await StoreSnapshotAsync(T.AddHours(-1), "auto", T.AddHours(-1), clock: null, mode: PumpModeState.Automatic);
        await StoreSpanAsync(T, "auto-later", PumpModeState.Automatic, T.AddMinutes(2));

        await FoldAsync(T, Mode("manual", T, PumpModeState.Manual));

        (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Should().ContainSingle(s => s.OriginalId == "auto-later").Which.EndTimestamp.Should().BeNull();
        (await ModeSpansAsync()).Should().ContainSingle(s => s.State == "Manual")
            .Which.Should().Be(("Manual", T, (DateTime?)T.AddMinutes(2)));
    }

    /// <summary>
    /// A pump clock set an hour back as it switches to Automatic, and a Manual status sent before that
    /// switch arrives three hours late, its pump time after Automatic started. Automatic is the newer mode,
    /// so the late status opens no Manual span, which the store would end Automatic at.
    /// </summary>
    [Fact]
    public async Task AnOlderModeArrivingLate_AfterTheStartOfANewerModeOfItsLine_OpensNothing()
    {
        await FoldAsync(T, Mode("auto", T, PumpModeState.Automatic, clock: T.AddHours(-1)));

        var late = await FoldAsync(T.AddHours(3), Mode("manual-late", T.AddMinutes(-30), PumpModeState.Manual, clock: T.AddMinutes(-30)));

        WritesNoSpan(late);
        (await ModeSpansAsync()).Should().BeEquivalentTo([("Automatic", T.AddHours(-1), (DateTime?)null)]);
    }

    /// <summary>
    /// A Manual status arrives late, sent seconds before the switch to Automatic, with one pump time. It would
    /// open at the instant Automatic starts, so it opens nothing.
    /// </summary>
    [Fact]
    public async Task AnOlderModeArrivingLate_AtTheStartOfANewerModeOfItsLine_OpensNothing()
    {
        await FoldAsync(T.AddSeconds(5), Mode("auto", T.AddSeconds(5), PumpModeState.Automatic, clock: T));

        var late = await FoldAsync(T.AddSeconds(10), Mode("manual-late", T, PumpModeState.Manual, clock: T));

        WritesNoSpan(late);
        (await ModeSpansAsync()).Should().BeEquivalentTo([("Automatic", T, (DateTime?)null)]);
    }

    /// <summary>
    /// A pump clock set an hour back as it switches to Automatic, and Automatic ended by hand half an hour later.
    /// A Manual status sent before that switch arrives late, its pump time at that end. Automatic no longer runs
    /// there, so Manual opens at that end.
    /// </summary>
    [Fact]
    public async Task AnOlderModeArrivingLate_AtTheEndOfANewerModeOfItsLine_OpensThere()
    {
        await FoldAsync(T.AddMinutes(10), Mode("auto", T.AddMinutes(10), PumpModeState.Automatic, clock: T.AddHours(-1)));
        await _context.StateSpans.Where(s => s.State == PumpModeState.Automatic.ToString())
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.EndTimestamp, T.AddMinutes(-30)));
        _context.ChangeTracker.Clear();
        await FoldAsync(T.AddMinutes(15), Suspension("between", T.AddMinutes(5), suspended: false));

        await FoldAsync(T.AddHours(3), Mode("manual-late", T, PumpModeState.Manual, clock: T.AddMinutes(-30)));

        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("Automatic", T.AddHours(-1), (DateTime?)T.AddMinutes(-30)),
            ("Manual", T.AddMinutes(-30), (DateTime?)null),
        ]);
    }

    /// <summary>
    /// The suspension twin of <see cref="AnOlderModeArrivingLate_AfterTheStartOfANewerModeOfItsLine_OpensNothing"/>:
    /// a pump clock set an hour back as it suspends, and a suspended status sent before that suspend arrives three
    /// hours late, its pump time after the suspension started. The suspension is the newer one, so the late status
    /// opens no span, which the store would end the suspension at.
    /// </summary>
    [Fact]
    public async Task AnOlderSuspendArrivingLate_AfterTheStartOfANewerSuspension_OpensNothing()
    {
        await FoldAsync(T.AddHours(-2), Suspension("before", T.AddHours(-2), suspended: false, clock: T.AddHours(-2)));
        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T.AddHours(-1)));

        var late = await FoldAsync(
            T.AddHours(3), Suspension("suspend-late", T.AddMinutes(-30), suspended: true, clock: T.AddMinutes(-30)));

        WritesNoSpan(late);
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddHours(-1), (DateTime?)null)]);
    }

    /// <summary>
    /// Two statuses of one suspend, seconds apart with one pump time, in the order sent or the second arriving
    /// first. The suspension opens once, at the pump's time.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoStatusesOfOneSuspendSecondsApart_InEitherOrder_OpenOneSuspension(bool secondFirst)
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        var first = Suspension("suspend", T, suspended: true, clock: T);
        var second = Suspension("suspend-again", T.AddSeconds(5), suspended: true, clock: T);
        if (secondFirst)
        {
            await FoldAsync(T.AddSeconds(5), second);
            WritesNoSpan(await FoldAsync(T.AddSeconds(10), first));
        }
        else
        {
            await FoldAsync(T, first);
            WritesNoSpan(await FoldAsync(T.AddSeconds(5), second));
        }

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T, (DateTime?)null)]);
    }

    /// <summary>
    /// Paired snapshots of one suspend share a sent time, with pump clocks a minute apart, as Trio uploads them.
    /// The first opens the suspension. The second reads the pump as delivering before it, and that open suspension
    /// covers it. A resume ends the suspension. A delivering status dated before the pair then arrives late, so both
    /// snapshots are folded again: the suspension stays one span, ended at the resume. Each status sent again
    /// writes nothing.
    /// </summary>
    [Fact]
    public async Task PairedSnapshotsOfOneSuspend_ThenAResumeAndALateDeliveringStatus_StayOneSuspension()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        var first = Suspension("paired-first", T, suspended: true, clock: T.AddMinutes(-2));
        var second = Suspension("paired-second", T, suspended: true, clock: T.AddMinutes(-1));
        await FoldAsync(T, first);
        WritesNoSpan(await FoldAsync(T.AddSeconds(1), second));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddMinutes(-2), (DateTime?)null)]);

        var resume = Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(30));
        await FoldAsync(T.AddMinutes(30), resume);
        var late = Suspension("delivering-late", T.AddMinutes(-30), suspended: false, clock: T.AddMinutes(-30));
        await FoldAsync(T.AddMinutes(40), late);
        List<(DateTime, DateTime?)> expected = [(T.AddMinutes(-2), T.AddMinutes(30))];

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);

        foreach (var status in new[] { first, second, resume, late })
            WritesNoSpan(await FoldAsync(T.AddHours(2), status));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
    }

    /// <summary>
    /// Of paired snapshots of one suspend, the one with a pump clock a day ahead opens a suspension, which the
    /// resume ends at its own start. The other arrives after the resume. A suspension ended at its own start
    /// covers nothing, so the other opens the suspension and the resume ends it.
    /// </summary>
    [Fact]
    public async Task PairedSnapshots_TheOneADayAheadEndedAtItsOwnStart_TheOtherOpensTheSuspension()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("paired-ahead", T, suspended: true, clock: DayAhead));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(30)));

        await FoldAsync(T.AddMinutes(40), Suspension("paired", T, suspended: true, clock: T));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T, (DateTime?)T.AddMinutes(30)), (DayAhead, (DateTime?)DayAhead)]);
    }

    /// <summary>
    /// A suspended status arrives late, sent at the same time as a Manual status that a later switch ended. Only a
    /// suspension opened by a status sent with it covers a suspend, so it opens a suspension at its time. The mode
    /// status after it does not say whether the pump is suspended, so it does not end it.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_SentWithAModeStatus_OpensItsSuspension()
    {
        await FoldAsync(T.AddHours(-1), Mode("auto", T.AddHours(-1), PumpModeState.Automatic));
        await FoldAsync(T, Mode("manual", T, PumpModeState.Manual));
        await FoldAsync(T.AddMinutes(30), Mode("auto-again", T.AddMinutes(30), PumpModeState.Automatic));

        await FoldAsync(T.AddMinutes(40), Suspension("suspend-late", T, suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal((T, (DateTime?)null));
    }

    /// <summary>
    /// The late Manual status of <see cref="AnOlderModeArrivingLate_AfterTheStartOfANewerModeOfItsLine_OpensNothing"/>
    /// sent again, or replayed as the refold job replays it, after later switches have ended the newer
    /// Automatic span. It still falls inside that span, so it opens nothing, as it did the first time.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOlderModeArrivingLate_FoldedAgainAfterTheNewerModeEnded_OpensNothing(bool replayed)
    {
        await FoldAsync(T, Mode("auto", T, PumpModeState.Automatic, clock: T.AddHours(-1)));
        await FoldAsync(T.AddHours(3), Mode("manual-late", T.AddMinutes(-30), PumpModeState.Manual, clock: T.AddMinutes(-30)));
        await FoldAsync(T.AddHours(4), Mode("manual", T.AddHours(4), PumpModeState.Manual, clock: T.AddHours(4)));
        await FoldAsync(T.AddHours(5), Mode("auto-again", T.AddHours(5), PumpModeState.Automatic, clock: T.AddHours(5)));
        List<(string?, DateTime, DateTime?)> expected =
        [
            ("Automatic", T.AddHours(-1), T.AddHours(4)),
            ("Manual", T.AddHours(4), T.AddHours(5)),
            ("Automatic", T.AddHours(5), null),
        ];
        (await ModeSpansAsync()).Should().BeEquivalentTo(expected);

        if (replayed)
        {
            _clock.AdjustTime(new DateTimeOffset(T.AddHours(6)));
            var late = await _context.PumpSnapshots.AsNoTracking()
                .Where(p => p.Timestamp == T.AddMinutes(-30)).Select(p => p.Id).ToListAsync();
            await _decomposer.ReplayPumpModesAsync(late, WriteOrigin.Live);
        }
        else
        {
            WritesNoSpan(await FoldAsync(
                T.AddHours(6), Mode("manual-late", T.AddMinutes(-30), PumpModeState.Manual, clock: T.AddMinutes(-30))));
        }

        (await ModeSpansAsync()).Should().BeEquivalentTo(expected);
    }

    /// <summary>
    /// A switch to Manual dated two hours ahead ends Automatic when it arrived, whether or not another source
    /// stored a Manual span dated a day ahead that the store ended Automatic at. The switch ends that span at
    /// its own start, which releases Automatic to the switch.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASwitchToManualDatedAhead_EndsAutomaticWhenItArrived_WithOrWithoutAnAheadManualSpan(bool aheadSpan)
    {
        await FoldAsync(T, Mode("auto", T, PumpModeState.Automatic));
        if (aheadSpan)
            await StoreSpanAsync(T.AddMinutes(30), "manual-ahead", PumpModeState.Manual, DayAhead);

        await FoldAsync(T.AddHours(1), Mode("manual", T.AddHours(1), PumpModeState.Manual, clock: T.AddHours(3)));

        List<(string?, DateTime, DateTime?)> expected =
        [
            ("Automatic", T, T.AddHours(1)),
            ("Manual", T.AddHours(3), null),
        ];
        if (aheadSpan)
            expected.Add(("Manual", DayAhead, DayAhead));
        (await ModeSpansAsync()).Should().BeEquivalentTo(expected);
    }

    /// <summary>
    /// A status folded again long after the history that followed it reads the stored spans once, however
    /// many spans the store holds between it and the open one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStatusFoldedAgainBeforeALongHistory_ReadsTheGuardedSpansOnce(bool replayed)
    {
        for (var i = 0; i < 30; i++)
        {
            var at = T.AddHours(i);
            await FoldAsync(at, Mode($"switch-{i}", at, i % 2 == 0 ? PumpModeState.Automatic : PumpModeState.Manual));
        }
        var before = await ModeSpansAsync();
        _clock.AdjustTime(new DateTimeOffset(T.AddHours(31)));
        _spanCalls.Clear();

        if (replayed)
        {
            var second = await _context.PumpSnapshots.AsNoTracking()
                .Where(p => p.Timestamp == T.AddHours(1)).Select(p => p.Id).ToListAsync();
            await _decomposer.ReplayPumpModesAsync(second, WriteOrigin.Live);
        }
        else
        {
            await FoldAsync(T.AddHours(31), Mode("switch-1", T.AddHours(1), PumpModeState.Manual));
        }

        _spanCalls.Count(c => c.Name == nameof(IStateSpanService.GetStateSpansKeyedOrEndingPastClampAsync)).Should().Be(1);
        (await ModeSpansAsync()).Should().BeEquivalentTo(before);
    }

    /// <summary>
    /// Another source stores a Manual span dated a day ahead, which the store ends Automatic at, then spans
    /// of alternating modes two hours apart, each of which the store ends the one before at. A switch to
    /// Manual dated two hours ahead ends every ahead span at its own start, which releases the chain back to
    /// the real Automatic, and that ends when the switch arrived.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ASwitchToManualDatedAhead_ReleasesStackedAheadSpans_AndEndsAutomaticWhenItArrived(int stacked)
    {
        await FoldAsync(T, Mode("auto", T, PumpModeState.Automatic));
        var ahead = Enumerable.Range(0, stacked)
            .Select(i => (State: i % 2 == 0 ? PumpModeState.Manual : PumpModeState.Automatic, Start: DayAhead.AddHours(2 * i)))
            .ToList();
        for (var i = 0; i < stacked; i++)
            await StoreSpanAsync(T.AddMinutes(30 + 10 * i), $"ahead-{i}", ahead[i].State, ahead[i].Start);

        await FoldAsync(T.AddHours(1), Mode("manual", T.AddHours(1), PumpModeState.Manual, clock: T.AddHours(3)));

        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("Automatic", T, (DateTime?)T.AddHours(1)),
            ("Manual", T.AddHours(3), (DateTime?)null),
            .. ahead.Select(a => ((string?)a.State.ToString(), a.Start, (DateTime?)a.Start)),
        ]);
    }

    /// <summary>
    /// A switch to Manual ends an open span of any loop mode, as another source wrote one, where the fold
    /// ends the mode it leaves: here when the switch dated ahead arrived, not where Manual starts.
    /// </summary>
    [Fact]
    public async Task ASwitchToManual_EndsAnOpenModeOfItsLineThatAnotherSourceWrote()
    {
        await StoreSpanAsync(T.AddHours(-1), "limited", PumpModeState.Limited, T.AddHours(-1));

        await FoldAsync(T, Mode("manual", T, PumpModeState.Manual, clock: T.AddHours(1)));

        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("Limited", T.AddHours(-1), (DateTime?)T),
            ("Manual", T.AddHours(1), (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A Manual span another source stored in another case is Manual: the Manual transition finds it open and
    /// writes nothing.
    /// </summary>
    [Theory]
    [InlineData("manual")]
    [InlineData("MANUAL")]
    public async Task ASwitchToManual_FindsAManualSpanStoredInAnotherCaseOpen_AndWritesNothing(string stored)
    {
        await StoreSpanAsync(T.AddHours(-1), "stored", stored, T.AddHours(-1));

        var result = await FoldAsync(T, Mode("manual", T, PumpModeState.Manual));

        WritesNoSpan(result);
        (await ModeSpansAsync()).Should().Equal([(stored, T.AddHours(-1), (DateTime?)null)]);
    }

    /// <summary>A mode of another name stored in another case is ended by a switch to Manual, as in the case the fold writes.</summary>
    [Fact]
    public async Task ASwitchToManual_EndsAnOpenModeOfAnotherNameStoredInAnotherCase()
    {
        await StoreSpanAsync(T.AddHours(-1), "stored", "automatic", T.AddHours(-1));

        await FoldAsync(T, Mode("manual", T, PumpModeState.Manual));

        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("automatic", T.AddHours(-1), (DateTime?)T),
            ("Manual", T, (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A loop mode then Manual leave one history whether the fold writes the two modes or another source
    /// writes their spans and the store ends the first. The fold writes only Automatic and Manual; a Limited
    /// span another source wrote follows the same line through the store.
    /// </summary>
    [Theory]
    [InlineData(true, PumpModeState.Automatic)]
    [InlineData(false, PumpModeState.Automatic)]
    [InlineData(false, PumpModeState.Limited)]
    public async Task ALoopModeThenManual_TheFoldAndTheStoreLeaveOneHistory(bool folded, PumpModeState first)
    {
        if (folded)
        {
            await FoldAsync(T.AddHours(-1), Mode("first", T.AddHours(-1), first));
            await FoldAsync(T, Mode("manual", T, PumpModeState.Manual));
        }
        else
        {
            await StoreSpanAsync(T.AddHours(-1), "first", first, T.AddHours(-1));
            await StoreSpanAsync(T, "manual", PumpModeState.Manual, T);
        }

        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            (first.ToString(), T.AddHours(-1), (DateTime?)T),
            ("Manual", T, (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A pump whose clock runs fast (ten minutes, or an hour when it missed a daylight saving change)
    /// reports its suspend and its resume equally ahead, so its resume ends the suspension it opened.
    /// </summary>
    [Theory]
    [InlineData(10)]
    [InlineData(60)]
    public async Task AFastPump_ItsResumeEndsTheSuspensionItOpened(int minutesFast)
    {
        var fast = TimeSpan.FromMinutes(minutesFast);
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1) + fast));
        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T + fast));
        await FoldAsync(T.AddMinutes(90), Suspension("resume", T.AddMinutes(90), suspended: false, clock: T.AddMinutes(90) + fast));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T + fast, (DateTime?)(T.AddMinutes(90) + fast))]);
    }

    /// <summary>
    /// A pump 6 or 60 minutes fast suspends, and an older suspended status of that pump arrives three hours
    /// late. It was sent before the status that opened the suspension, so it is an older transition, whether
    /// its pump time is before the suspension arrived or after: it opens its own span at its pump time, which
    /// the store ends where the suspension starts, and leaves the suspension open for the real resume.
    /// </summary>
    [Theory]
    [InlineData(6, 30)]
    [InlineData(60, 90)]
    [InlineData(60, 30)]
    public async Task AFastPump_AnOlderSuspendArrivingLate_OpensBeforeTheSuspension_AndLeavesItForItsOwnResume(
        int minutesFast, int minutesOld)
    {
        var fast = TimeSpan.FromMinutes(minutesFast);
        var old = T.AddMinutes(-minutesOld);
        await FoldAsync(T.AddHours(-2), Suspension("before", T.AddHours(-2), suspended: false, clock: T.AddHours(-2) + fast));
        await FoldAsync(T, Suspension("suspend", T, suspended: true, clock: T + fast));

        await FoldAsync(T.AddHours(3), Suspension("suspend-late", old, suspended: true, clock: old + fast));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(old + fast, (DateTime?)(T + fast)), (T + fast, (DateTime?)null)]);

        await FoldAsync(T.AddHours(4), Suspension("resume", T.AddHours(4), suspended: false, clock: T.AddHours(4) + fast));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(old + fast, (DateTime?)(T + fast)), (T + fast, (DateTime?)(T.AddHours(4) + fast))]);
    }

    /// <summary>
    /// A pump an hour fast switches to Manual, and a Manual status of that pump half an hour older, its pump
    /// time after Manual arrived, arrives three hours late. It was sent before the status that opened Manual,
    /// so it leaves Manual open, and the next switch ends it.
    /// </summary>
    [Fact]
    public async Task AFastPump_AnOlderModeArrivingLate_LeavesTheModeForItsNextTransition()
    {
        var fast = TimeSpan.FromHours(1);
        var old = T.AddMinutes(-30);
        await FoldAsync(T.AddHours(-2), Mode("auto", T.AddHours(-2), PumpModeState.Automatic, clock: T.AddHours(-2) + fast));
        await FoldAsync(T, Mode("manual", T, PumpModeState.Manual, clock: T + fast));

        await FoldAsync(T.AddHours(3), Mode("manual-late", old, PumpModeState.Manual, clock: old + fast));
        await FoldAsync(T.AddHours(4), Mode("auto-again", T.AddHours(4), PumpModeState.Automatic, clock: T.AddHours(4) + fast));

        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("Automatic", T.AddHours(-2) + fast, (DateTime?)(T + fast)),
            ("Manual", T + fast, (DateTime?)(T.AddHours(4) + fast)),
            ("Automatic", T.AddHours(4) + fast, (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A source that sends each status some minutes after its time suspends and resumes after a suspension
    /// dated a day ahead was stored. Each status arrived late but is newer than the ahead span, so the suspend
    /// ends that span at its own start and opens the real suspension, which the resume ends.
    /// </summary>
    [Theory]
    [InlineData(10)]
    [InlineData(30)]
    public async Task ALaggedSource_ASuspensionDatedADayAhead_EndsAtItsOwnStart_AndTheRealSuspensionResumes(int minutesLate)
    {
        var lag = TimeSpan.FromMinutes(minutesLate);
        await FoldAsync(T.AddHours(-1) + lag, Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T.AddMinutes(-30), Suspension("ahead", DayAhead, suspended: true));

        await FoldAsync(T + lag, Suspension("suspend", T, suspended: true));
        await FoldAsync(T.AddHours(1) + lag, Suspension("resume", T.AddHours(1), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().BeEquivalentTo(
            [(DayAhead, (DateTime?)DayAhead), (T, (DateTime?)T.AddHours(1))]);
    }

    /// <summary>
    /// A connector that sends each mode some minutes after its time switches to Manual after a Manual span
    /// dated a day ahead was stored. The switch arrived late but is newer than the ahead span, so it ends that
    /// span at its own start and opens Manual, which the next switch ends.
    /// </summary>
    [Theory]
    [InlineData(10)]
    [InlineData(30)]
    public async Task ALaggedSource_AModeDatedADayAhead_EndsAtItsOwnStart_AndTheRealModeOpens(int minutesLate)
    {
        var lag = TimeSpan.FromMinutes(minutesLate);
        await FoldAsync(T.AddHours(-1) + lag, Mode("auto", T.AddHours(-1), PumpModeState.Automatic));
        await StoreSpanAsync(T.AddMinutes(-30), "manual-ahead", PumpModeState.Manual, DayAhead);

        await FoldAsync(T + lag, Mode("manual", T, PumpModeState.Manual));
        await FoldAsync(T.AddHours(1) + lag, Mode("auto-again", T.AddHours(1), PumpModeState.Automatic));

        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("Automatic", T.AddHours(-1), (DateTime?)T),
            ("Manual", DayAhead, (DateTime?)DayAhead),
            ("Manual", T, (DateTime?)T.AddHours(1)),
            ("Automatic", T.AddHours(1), (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A pump whose clock runs fast ends each mode at the next transition, and Automatic and Manual are
    /// never open together.
    /// </summary>
    [Theory]
    [InlineData(10)]
    [InlineData(60)]
    public async Task AFastPump_ItsModeTransitionsEndEachOther_AndNeverLeaveBothModesOpen(int minutesFast)
    {
        var fast = TimeSpan.FromMinutes(minutesFast);
        (DateTime Real, PumpModeState Mode)[] transitions =
            [(T, PumpModeState.Automatic), (T.AddMinutes(90), PumpModeState.Manual), (T.AddMinutes(180), PumpModeState.Automatic)];

        foreach (var (real, mode) in transitions)
        {
            await FoldAsync(real, Mode($"mode-{real:HHmm}", real, mode, clock: real + fast));
            (await ModeSpansAsync()).Count(s => s.End is null).Should().Be(1, "one mode is active at {0}", real);
        }

        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("Automatic", T + fast, (DateTime?)(T.AddMinutes(90) + fast)),
            ("Manual", T.AddMinutes(90) + fast, (DateTime?)(T.AddMinutes(180) + fast)),
            ("Automatic", T.AddMinutes(180) + fast, (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A snapshot that said Manual at a time a day ahead is judged as it arrived: decomposed again after
    /// the clock has passed that time, it gives the same spans.
    /// </summary>
    [Fact]
    public async Task ATransitionDatedADayAhead_DecomposedAgainAfterTheClockPassesIt_GivesTheSameSpans()
    {
        await FoldAsync(T.AddHours(-1), Mode("auto", T.AddHours(-1), PumpModeState.Automatic));
        await FoldAsync(T, Mode("manual-ahead", T, PumpModeState.Manual, clock: DayAhead));
        var first = await ModeSpansAsync();

        await FoldAsync(DayAhead.AddHours(1), Mode("manual-ahead", T, PumpModeState.Manual, clock: DayAhead));

        (await ModeSpansAsync()).Should().BeEquivalentTo(first);
        first.Should().BeEquivalentTo(
        [
            ("Automatic", T.AddHours(-1), (DateTime?)T),
            ("Manual", DayAhead, (DateTime?)null),
        ]);
    }

    public static TheoryData<string> LateSequences =>
        ["suspend-before-late-resume", "late-resume-and-suspend", "suspend-between-late-resume-and-resume",
            "still-between-late-resume-and-resume", "late-resume-with-a-later-suspension-open",
            "late-suspend-inside-the-cut-after-a-later-resume", "late-resume-and-suspend-with-a-later-suspension-open",
            "late-suspend-before-a-resume-with-a-later-suspension-open",
            "late-suspend-before-a-suspension-a-resume-ended-with-a-later-one-open"];

    /// <summary>Statuses, each with the minute it arrives, of which some are dated before ones stored earlier.</summary>
    private static (int Arrives, DeviceStatus Status)[] LateSequence(string name) => name switch
    {
        "suspend-before-late-resume" =>
        [
            (-60, Suspension("before", T.AddHours(-1), suspended: false)),
            (0, Suspension("suspend", T, suspended: true)),
            (46, Suspension("suspend-again", T.AddMinutes(45), suspended: true)),
            (50, Suspension("resume-late", T.AddMinutes(30), suspended: false)),
            (60, Suspension("still", T.AddMinutes(60), suspended: true)),
            (75, Suspension("still-again", T.AddMinutes(75), suspended: true)),
            (90, Suspension("resume", T.AddMinutes(90), suspended: false)),
        ],
        "late-resume-and-suspend" =>
        [
            (-60, Suspension("before", T.AddHours(-1), suspended: false)),
            (0, Suspension("suspend", T, suspended: true)),
            (15, Suspension("still", T.AddMinutes(15), suspended: true)),
            (30, Suspension("resume", T.AddMinutes(30), suspended: false)),
            (40, Suspension("resume-late", T.AddMinutes(18), suspended: false)),
            (41, Suspension("suspend-late", T.AddMinutes(20), suspended: true)),
        ],
        "suspend-between-late-resume-and-resume" =>
        [
            (-60, Suspension("before", T.AddHours(-1), suspended: false)),
            (0, Suspension("suspend", T, suspended: true)),
            (46, Suspension("suspend-again", T.AddMinutes(45), suspended: true)),
            (60, Suspension("still", T.AddMinutes(60), suspended: true)),
            (90, Suspension("resume", T.AddMinutes(90), suspended: false)),
            (100, Suspension("resume-late", T.AddMinutes(30), suspended: false)),
        ],
        "late-resume-with-a-later-suspension-open" =>
        [
            (-60, Suspension("before", T.AddHours(-1), suspended: false)),
            (0, Suspension("suspend", T, suspended: true)),
            (60, Suspension("still", T.AddMinutes(60), suspended: true)),
            (90, Suspension("resume", T.AddMinutes(90), suspended: false)),
            (100, Suspension("suspend-new", T.AddMinutes(100), suspended: true)),
            (110, Suspension("resume-late", T.AddMinutes(30), suspended: false)),
        ],
        "late-suspend-inside-the-cut-after-a-later-resume" =>
        [
            .. LateSequence("late-resume-with-a-later-suspension-open"),
            (120, Suspension("resume-new", T.AddMinutes(120), suspended: false)),
            (130, Suspension("suspend-late", T.AddMinutes(45), suspended: true)),
        ],
        "late-resume-and-suspend-with-a-later-suspension-open" =>
        [
            (-60, Suspension("before", T.AddHours(-1), suspended: false)),
            (0, Suspension("suspend", T, suspended: true)),
            (15, Suspension("still", T.AddMinutes(15), suspended: true)),
            (30, Suspension("resume", T.AddMinutes(30), suspended: false)),
            (60, Suspension("suspend-new", T.AddMinutes(60), suspended: true)),
            (70, Suspension("resume-late", T.AddMinutes(18), suspended: false)),
            (71, Suspension("suspend-late", T.AddMinutes(20), suspended: true)),
        ],
        "late-suspend-before-a-resume-with-a-later-suspension-open" =>
        [
            (-60, Suspension("before", T.AddHours(-1), suspended: false)),
            (30, Suspension("delivering", T.AddMinutes(30), suspended: false)),
            (100, Suspension("suspend-new", T.AddMinutes(100), suspended: true)),
            (110, Suspension("suspend-late", T.AddMinutes(20), suspended: true)),
        ],
        "late-suspend-before-a-suspension-a-resume-ended-with-a-later-one-open" =>
        [
            (-60, Suspension("before", T.AddHours(-1), suspended: false)),
            (50, Suspension("suspend", T.AddMinutes(50), suspended: true)),
            (90, Suspension("resume", T.AddMinutes(90), suspended: false)),
            (100, Suspension("suspend-new", T.AddMinutes(100), suspended: true)),
            (110, Suspension("suspend-late", T.AddMinutes(20), suspended: true)),
        ],
        _ =>
        [
            (-60, Suspension("before", T.AddHours(-1), suspended: false)),
            (0, Suspension("suspend", T, suspended: true)),
            (15, Suspension("still", T.AddMinutes(15), suspended: true)),
            (25, Suspension("still-again", T.AddMinutes(25), suspended: true)),
            (30, Suspension("resume", T.AddMinutes(30), suspended: false)),
            (40, Suspension("resume-late", T.AddMinutes(18), suspended: false)),
        ],
    };

    private async Task FoldEachAsync((int Arrives, DeviceStatus Status)[] sequence)
    {
        foreach (var (arrives, status) in sequence)
            await FoldAsync(T.AddMinutes(arrives), status);
    }

    /// <summary>
    /// The suspensions the pump had, whichever status of a sequence arrives late:
    /// <list type="bullet">
    /// <item><description>A suspend dated 12:45 arrives before the resume dated 12:30 that comes before it, so the
    /// suspend is folded again against that resume when it arrives.</description></item>
    /// <item><description>A late resume dated 12:18 and a late suspend dated 12:20 arrive inside a suspension
    /// resumed at 12:30: the pump delivered from 12:18 to 12:20.</description></item>
    /// <item><description>A late resume dated 12:30 arrives inside a suspension resumed at 13:30, with a suspend
    /// dated 12:45 stored between: the suspend opens a suspension that the 13:30 resume ends.</description></item>
    /// <item><description>A late resume dated 12:18 arrives inside a suspension resumed at 12:30, with a suspended
    /// status dated 12:25 stored between: the suspension it opens ends at the 12:30 resume.</description></item>
    /// <item><description>A late resume dated 12:30 arrives inside a suspension resumed at 13:30 while a suspension
    /// from 13:40 is open: the suspended status dated 13:00 opens a suspension that ends at 13:30.</description></item>
    /// <item><description>Then, after a resume at 14:00, a late suspend dated 12:45 opens a suspension that ends where
    /// the one from 13:00 starts.</description></item>
    /// <item><description>A late resume dated 12:18 and a late suspend dated 12:20 arrive inside a suspension resumed
    /// at 12:30 while a suspension from 13:00 is open.</description></item>
    /// <item><description>A late suspend dated 12:20 arrives while a suspension from 13:40 is open: it opens a
    /// suspension that the delivering status dated 12:30 ends, or that ends where the suspension from 12:50
    /// starts.</description></item>
    /// </list>
    /// </summary>
    [Theory]
    [MemberData(nameof(LateSequences))]
    public async Task ASequenceWithALateStatus_StoresTheSuspensionsThePumpHad(string sequence)
    {
        await FoldEachAsync(LateSequence(sequence));

        List<(DateTime, DateTime?)> expected = sequence switch
        {
            "suspend-before-late-resume" or "suspend-between-late-resume-and-resume" =>
                [(T, (DateTime?)T.AddMinutes(30)), (T.AddMinutes(45), (DateTime?)T.AddMinutes(90))],
            "late-resume-and-suspend" =>
                [(T, (DateTime?)T.AddMinutes(18)), (T.AddMinutes(20), (DateTime?)T.AddMinutes(30))],
            "late-resume-with-a-later-suspension-open" =>
            [
                (T, (DateTime?)T.AddMinutes(30)), (T.AddMinutes(60), (DateTime?)T.AddMinutes(90)),
                (T.AddMinutes(100), (DateTime?)null),
            ],
            "late-suspend-inside-the-cut-after-a-later-resume" =>
            [
                (T, (DateTime?)T.AddMinutes(30)), (T.AddMinutes(45), (DateTime?)T.AddMinutes(60)),
                (T.AddMinutes(60), (DateTime?)T.AddMinutes(90)), (T.AddMinutes(100), (DateTime?)T.AddMinutes(120)),
            ],
            "late-resume-and-suspend-with-a-later-suspension-open" =>
            [
                (T, (DateTime?)T.AddMinutes(18)), (T.AddMinutes(20), (DateTime?)T.AddMinutes(30)),
                (T.AddMinutes(60), (DateTime?)null),
            ],
            "late-suspend-before-a-resume-with-a-later-suspension-open" =>
                [(T.AddMinutes(20), (DateTime?)T.AddMinutes(30)), (T.AddMinutes(100), (DateTime?)null)],
            "late-suspend-before-a-suspension-a-resume-ended-with-a-later-one-open" =>
            [
                (T.AddMinutes(20), (DateTime?)T.AddMinutes(50)), (T.AddMinutes(50), (DateTime?)T.AddMinutes(90)),
                (T.AddMinutes(100), (DateTime?)null),
            ],
            _ => [(T, (DateTime?)T.AddMinutes(18)), (T.AddMinutes(25), (DateTime?)T.AddMinutes(30))],
        };
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
    }

    /// <summary>Each status of a sequence with a late status, sent again once all are stored, writes nothing.</summary>
    [Theory]
    [MemberData(nameof(LateSequences))]
    public async Task AStatusOfASequenceWithALateStatus_SentAgain_WritesNothing(string sequence)
    {
        var statuses = LateSequence(sequence);
        await FoldEachAsync(statuses);
        var stored = await SpansAsync(PumpModeState.Suspended);

        foreach (var (_, status) in statuses)
            WritesNoSpan(await FoldAsync(T.AddHours(3), status));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(stored);
    }

    /// <summary>
    /// A suspended status dated inside a stored suspension arrives late. It does not change the suspension, and
    /// the resume after it, folded again against it, finds the end it already gave.
    /// </summary>
    [Fact]
    public async Task ALateStatusThatChangesNothing_WritesNothing()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));
        await FoldAsync(T.AddMinutes(10), Suspension("resume", T.AddMinutes(10), suspended: false));

        WritesNoSpan(await FoldAsync(T.AddMinutes(40), Suspension("still-late", T.AddMinutes(5), suspended: true)));
        WritesNoSpan(
            await FoldAsync(T.AddMinutes(45), Suspension("delivering-late", T.AddMinutes(-30), suspended: false)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T, (DateTime?)T.AddMinutes(10))]);
    }

    /// <summary>
    /// A suspended status dated between two stored delivering ones arrives after both. Its suspension ends at
    /// the delivering status after it, so the pump does not read as suspended now.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateSuspendBeforeAStoredResume_EndsAtThatResume(bool oneBatch)
    {
        var first = Suspension("first", T.AddMinutes(-30), suspended: false);
        var next = Suspension("next", T.AddMinutes(-20), suspended: false);
        if (oneBatch)
        {
            await FoldAsync(T.AddMinutes(-20), first, next);
        }
        else
        {
            await FoldAsync(T.AddMinutes(-30), first);
            await FoldAsync(T.AddMinutes(-20), next);
        }

        await FoldAsync(T.AddMinutes(-10), Suspension("suspend-late", T.AddMinutes(-25), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddMinutes(-25), (DateTime?)T.AddMinutes(-20))]);
    }

    /// <summary>Two late suspended statuses in one upload each end at the stored delivering status after them.</summary>
    [Fact]
    public async Task TwoLateSuspendsInOneUpload_EachEndAtTheStoredResumeAfterIt()
    {
        await FoldAsync(T.AddMinutes(-30), Suspension("first", T.AddMinutes(-30), suspended: false));
        await FoldAsync(T.AddMinutes(-20), Suspension("next", T.AddMinutes(-20), suspended: false));
        await FoldAsync(T.AddMinutes(20), Suspension("later", T.AddMinutes(20), suspended: false));
        await FoldAsync(T.AddMinutes(30), Suspension("last", T.AddMinutes(30), suspended: false));

        await FoldAsync(
            T.AddMinutes(40),
            Suspension("suspend-late", T.AddMinutes(-25), suspended: true),
            Suspension("suspend-later", T.AddMinutes(25), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(-25), (DateTime?)T.AddMinutes(-20)), (T.AddMinutes(25), (DateTime?)T.AddMinutes(30))]);
    }

    /// <summary>
    /// A late resume ends the suspension it is dated inside, and no other: not one that starts at the resume's
    /// time, and not one dated a day ahead that the fold would take as overtaken.
    /// </summary>
    [Fact]
    public async Task ALateResume_EndsOnlyTheSuspensionItIsDatedInside()
    {
        await FoldAsync(T.AddHours(-2), Suspension("before", T.AddHours(-2), suspended: false));
        await FoldAsync(T.AddHours(-1), Suspension("suspend", T.AddHours(-1), suspended: true));
        await FoldAsync(T.AddMinutes(-30), Suspension("resume", T.AddMinutes(-30), suspended: false));
        await StoreEndedSpanAsync(T.AddMinutes(-50), "at-resume", T.AddMinutes(-45), T.AddMinutes(-40));
        await StoreEndedSpanAsync(T.AddMinutes(-50), "ahead", DayAhead, DayAhead.AddHours(1));

        await FoldAsync(T.AddHours(3), Suspension("resume-late", T.AddMinutes(-45), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T.AddHours(-1), (DateTime?)T.AddMinutes(-45)),
            (T.AddMinutes(-45), (DateTime?)T.AddMinutes(-40)),
            (DayAhead, (DateTime?)DayAhead.AddHours(1)),
        ]);
    }

    /// <summary>
    /// A suspension with no resume stored, ended by hand, keeps that end when a resume status dated inside it
    /// arrives late after a status still suspended: no stored record gave the end, and the late status writes no
    /// suspension inside it.
    /// </summary>
    [Fact]
    public async Task ALateResume_InsideASuspensionEndedByHand_KeepsThatEnd()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));
        await FoldAsync(T.AddMinutes(15), Suspension("still", T.AddMinutes(15), suspended: true));
        await EndByHandAsync(T, T.AddHours(2));

        var result = await FoldAsync(T.AddHours(3), Suspension("resume-late", T.AddHours(1), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T, (DateTime?)T.AddHours(2))]);
        WritesNoSpan(result);
    }

    /// <summary>
    /// A suspended status arrives late, dated inside a suspension the store ended at the next, which starts where it
    /// ends and which the store ended at a third that no record ended. Moved past the first, the late suspension
    /// starts inside the next, not beside it, so it is moved to the third and opens nothing there.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideASuspensionTheStoreEndedAtTheNext_DoesNotOverlapTheNext()
    {
        await FoldAsync(T, Suspension("delivering", T, suspended: false));
        await StoreSpanAsync(T.AddMinutes(1), "other-suspension", PumpModeState.Suspended, T.AddMinutes(10));
        await StoreSpanAsync(T.AddMinutes(2), "other-suspension-next", PumpModeState.Suspended, T.AddMinutes(20));
        await StoreEndedSpanAsync(T.AddMinutes(3), "other-suspension-third", T.AddMinutes(40), T.AddMinutes(50), source: "other");

        await FoldAsync(T.AddMinutes(60), Suspension("suspend-late", T.AddMinutes(15), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T.AddMinutes(10), (DateTime?)T.AddMinutes(20)),
            (T.AddMinutes(20), (DateTime?)T.AddMinutes(40)),
            (T.AddMinutes(40), (DateTime?)T.AddMinutes(50)),
        ]);
    }

    /// <summary>
    /// A suspended status arrives late, dated inside a suspension a person shortened by hand. It puts back none of
    /// the time the person removed.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideASuspensionShortenedByHand_PutsNothingBack()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(30), suspended: false));
        await EndByHandAsync(T, T.AddMinutes(20));

        await FoldAsync(T.AddMinutes(90),
            Suspension("resume-late", T.AddMinutes(3), suspended: false),
            Suspension("suspend-late", T.AddMinutes(5), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T, (DateTime?)T.AddMinutes(20))]);
    }

    /// <summary>
    /// A late upload holds a suspended status dated inside a suspension another writer stored, the delivering status
    /// that ended that one, then a suspend and its resume. The suspend comes between that end and the later resume,
    /// so the late status has no resume of its own after that end and opens nothing.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_WithAStatusSuspendBeforeTheNextResume_OpensNothing()
    {
        await FoldAsync(T, Suspension("delivering", T, suspended: false));
        await StoreEndedSpanAsync(T.AddMinutes(1), "other-suspension", T.AddMinutes(10), T.AddMinutes(20), source: "other");

        await FoldAsync(T.AddMinutes(60),
            Suspension("suspend-late", T.AddMinutes(15), suspended: true),
            Suspension("resume", T.AddMinutes(20), suspended: false),
            Suspension("suspend-again", T.AddMinutes(30), suspended: true),
            Suspension("resume-again", T.AddMinutes(40), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(10), (DateTime?)T.AddMinutes(20)), (T.AddMinutes(30), (DateTime?)T.AddMinutes(40))]);
    }

    /// <summary>
    /// A late resume cuts a suspension a status resumed, and the late status owns the cut.
    /// </summary>
    [Fact]
    public async Task ALateResume_InsideASuspensionAStatusResumed_OwnsTheCut()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));
        await FoldAsync(T.AddMinutes(60), Suspension("resume", T.AddMinutes(60), suspended: false));

        var result = (GroupedDecomposition)await FoldAsync(
            T.AddMinutes(90), Suspension("resume-late", T.AddMinutes(10), suspended: false));

        var cut = result.UpdatedRecords.OfType<StateSpan>().Should().ContainSingle().Which;
        cut.EndTimestamp.Should().Be(T.AddMinutes(10));
        result.GroupOf(cut).Should().NotBeNull();
    }

    /// <summary>
    /// A suspension ends where its resume took effect, dated by the pump before it opened but sent after its
    /// status. A suspended status the pump dates inside it, sent after that end, arrives late with no resume dated
    /// after it, and opens a suspension from when it was sent.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideASuspensionAnOvertakenResumeEnded_OpensWhenSent()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1)));
        await FoldAsync(T.AddMinutes(10), Suspension("suspend", T.AddMinutes(10), suspended: true, clock: T.AddMinutes(10)));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(5)));

        await FoldAsync(T.AddMinutes(60), Suspension("suspend-late", T.AddMinutes(40), suspended: true, clock: T.AddMinutes(15)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(10), (DateTime?)T.AddMinutes(30)), (T.AddMinutes(40), (DateTime?)null)]);
    }

    /// <summary>
    /// A resume after a suspended status that opened no suspension backfills one from that status, with ended
    /// suspensions of the pump before and after its time, the earlier around a delivering status in the same upload:
    /// neither holds it.
    /// </summary>
    [Fact]
    public async Task AResume_BetweenEndedSuspensions_BackfillsTheSuspension()
    {
        await StoreSnapshotAsync(T, "suspended", T, clock: null);
        await StoreEndedSpanAsync(T.AddMinutes(1), "before", T.AddMinutes(-30), T.AddMinutes(-20));
        await StoreEndedSpanAsync(T.AddMinutes(2), "after", T.AddMinutes(20), T.AddMinutes(30));

        await FoldAsync(T.AddMinutes(10),
            Suspension("delivering-before", T.AddMinutes(-25), suspended: false),
            Suspension("resume", T.AddMinutes(10), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T.AddMinutes(-30), (DateTime?)T.AddMinutes(-20)),
            (T, (DateTime?)T.AddMinutes(10)),
            (T.AddMinutes(20), (DateTime?)T.AddMinutes(30)),
        ]);
    }

    /// <summary>
    /// A resume after a suspended status that opened no suspension, with a stored suspension between them. The
    /// suspension it backfills ends where that one starts, whether that one ended as the resume was sent or before.
    /// </summary>
    [Theory]
    [InlineData(6)]
    [InlineData(10)]
    public async Task AResume_PastAStoredSuspension_BackfillsUpToItsStart(int sentMinute)
    {
        await StoreSnapshotAsync(T.AddMinutes(2), "suspended", T.AddMinutes(2), clock: null);
        await StoreEndedSpanAsync(T.AddMinutes(6), "between", T.AddMinutes(4), T.AddMinutes(6));

        await FoldAsync(
            T.AddMinutes(sentMinute), Suspension("resume", T.AddMinutes(sentMinute), suspended: false, clock: T.AddMinutes(10)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(2), (DateTime?)T.AddMinutes(4)), (T.AddMinutes(4), (DateTime?)T.AddMinutes(6))]);
    }

    /// <summary>
    /// A late resume cuts a suspension that covered a stored suspended status, on a pump whose clock jumps. The status
    /// after the resume is folded again, and an earlier status opened a suspension that ends after the cut. The status
    /// opens at its own time and runs to the old end, and nothing opens past it.
    /// </summary>
    [Fact]
    public async Task ALateResumeThatCuts_OpensTheStatusAfterItInsideTheCut_NotAfterALaterSuspension()
    {
        await FoldAsync(
            T.AddMinutes(120),
            Suspension("suspend", T.AddMinutes(41), suspended: true, clock: T.AddMinutes(40)),
            Suspension("suspend-before", T.AddMinutes(31), suspended: true, clock: T.AddMinutes(30)),
            Suspension("resume", T.AddMinutes(100), suspended: false));
        await FoldAsync(T.AddMinutes(121), Suspension("resume-ahead", T.AddMinutes(56), suspended: false, clock: T.AddMinutes(110)));
        await FoldAsync(T.AddMinutes(122), Suspension("covered", T.AddMinutes(54), suspended: true));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(30), (DateTime?)T.AddMinutes(100)), (T.AddMinutes(100), (DateTime?)T.AddMinutes(110))]);

        await FoldAsync(T.AddMinutes(124), Suspension("late-resume", T.AddMinutes(50), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T.AddMinutes(30), (DateTime?)T.AddMinutes(50)),
            (T.AddMinutes(54), (DateTime?)T.AddMinutes(100)),
            (T.AddMinutes(100), (DateTime?)T.AddMinutes(110)),
        ]);
    }

    /// <summary>
    /// A status on a pump clock that is behind, dated inside a late resume's cut. Its suspension opened after the cut
    /// one, and stays where it is: open while no resume follows it, or with the end its own resume gave it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALateResumeThatCuts_LeavesASuspensionSentAfterTheCutWhereItIs(bool resumed)
    {
        await FoldAsync(
            T.AddMinutes(121),
            Suspension("suspend", T.AddMinutes(30), suspended: true),
            Suspension("resume", T.AddMinutes(100), suspended: false));
        List<DeviceStatus> later =
        [
            Suspension("next", T.AddMinutes(105), suspended: true),
            Suspension("clock-behind", T.AddMinutes(110), suspended: true, clock: T.AddMinutes(60)),
        ];
        if (resumed)
            later.Add(Suspension("next-resume", T.AddMinutes(115), suspended: false));
        await FoldAsync(T.AddMinutes(122), [.. later]);

        await FoldAsync(
            T.AddMinutes(123),
            Suspension("late-resume", T.AddMinutes(50), suspended: false),
            Suspension("late-resume-between", T.AddMinutes(107), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T.AddMinutes(30), (DateTime?)T.AddMinutes(50)),
            (T.AddMinutes(105), (DateTime?)T.AddMinutes(107)),
            (T.AddMinutes(110), resumed ? T.AddMinutes(115) : (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A status sent after the cut suspension ended, which its pump clock dates inside the cut. A resume was sent after
    /// it, so it opens inside the cut and leaves no suspension open past that resume.
    /// </summary>
    [Fact]
    public async Task ALateResumeThatCuts_OpensAStatusSentAfterTheCutInsideIt_WhenAResumeFollowsIt()
    {
        await FoldAsync(
            T.AddMinutes(120),
            Suspension("clock-behind", T.AddMinutes(81), suspended: true, clock: T.AddMinutes(61)),
            Suspension("clock-ahead", T.AddMinutes(60), suspended: true, clock: T.AddMinutes(70)));
        await FoldAsync(
            T.AddMinutes(121),
            Suspension("resume", T.AddMinutes(90), suspended: false),
            Suspension("suspend", T.AddMinutes(40), suspended: true));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(40), (DateTime?)T.AddMinutes(70)), (T.AddMinutes(70), (DateTime?)T.AddMinutes(90))]);

        await FoldAsync(T.AddMinutes(122), Suspension("late-resume", T.AddMinutes(80), suspended: false, clock: T.AddMinutes(50)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T.AddMinutes(40), (DateTime?)T.AddMinutes(50)),
            (T.AddMinutes(61), (DateTime?)T.AddMinutes(70)),
            (T.AddMinutes(70), (DateTime?)T.AddMinutes(90)),
        ]);
    }

    /// <summary>
    /// The last status says suspended and its pump clock dates it inside a late resume's cut. No resume follows it, so
    /// its suspension stays open.
    /// </summary>
    [Fact]
    public async Task ALateResumeThatCuts_LeavesTheSuspensionOfAStatusNoResumeFollowsOpen()
    {
        await FoldAsync(
            T.AddMinutes(120),
            Suspension("resume-1", T.AddMinutes(11), suspended: false),
            Suspension("suspend-1", T.AddMinutes(10), suspended: true, clock: T.AddMinutes(50)));
        await FoldAsync(
            T.AddMinutes(121),
            Suspension("resume-2", T.AddMinutes(51), suspended: false),
            Suspension("resume-0", T, suspended: false),
            Suspension("suspend-2", T.AddMinutes(41), suspended: true, clock: T.AddMinutes(11)));
        await FoldAsync(T.AddMinutes(122), Suspension("last", T.AddMinutes(100), suspended: true));

        await FoldAsync(
            T.AddMinutes(123),
            Suspension("late-resume", T.AddMinutes(91), suspended: false),
            Suspension("late-suspend", T.AddMinutes(80), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T.AddMinutes(50), (DateTime?)T.AddMinutes(91)),
            (T.AddMinutes(120), (DateTime?)T.AddMinutes(121)),
            (T.AddMinutes(121), (DateTime?)null),
        ]);
    }

    /// <summary>
    /// Two resumes dated a day ahead in one upload, both ending a suspension when they arrive. The one sent last also
    /// ends the suspension sent between them, and each still finds the end it gave when the upload is sent again.
    /// </summary>
    [Fact]
    public async Task TwoResumesDatedAheadInOneUpload_TheSecondEndsTheSuspensionBetweenThem_AndSentAgainWriteNothing()
    {
        DeviceStatus[] upload =
        [
            Suspension("second-resume", T.AddMinutes(70), suspended: false, clock: DayAhead.AddMinutes(70)),
            Suspension("suspend", T.AddMinutes(10), suspended: true),
            Suspension("first-resume", T.AddMinutes(20), suspended: false, clock: DayAhead.AddMinutes(20)),
            Suspension("between", T.AddMinutes(40), suspended: true, clock: DayAhead.AddMinutes(40)),
        ];
        List<(DateTime, DateTime?)> expected =
        [
            (T.AddMinutes(10), T.AddMinutes(71)),
            (DayAhead.AddMinutes(40), DayAhead.AddMinutes(40)),
        ];

        await FoldAsync(T.AddMinutes(71), upload);
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);

        WritesNoSpan(await FoldAsync(T.AddMinutes(80), upload));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(expected);
    }

    /// <summary>
    /// A suspended status whose span a person deleted, sent again with the one after it. It still covers that one, so
    /// the resume after both leaves no suspension open.
    /// </summary>
    [Fact]
    public async Task AStatusWhoseSpanWasDeleted_SentAgain_LeavesTheResumeOfTheNextOne()
    {
        await FoldAsync(
            T.AddMinutes(120),
            Suspension("resume", T.AddMinutes(100), suspended: false, clock: T.AddMinutes(70)),
            Suspension("suspend", T.AddMinutes(80), suspended: true),
            Suspension("deleted", T.AddMinutes(60), suspended: true, clock: T.AddMinutes(90)));
        await FoldAsync(
            T.AddMinutes(121),
            Suspension("resume-before", T.AddMinutes(30), suspended: false),
            Suspension("resume-between", T.AddMinutes(70), suspended: false));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(90), (DateTime?)T.AddMinutes(100)), (T.AddMinutes(100), (DateTime?)null)]);
        await _context.StateSpans.Where(s => s.StartTimestamp == T.AddMinutes(90)).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.DeletedAt, T.AddMinutes(121))
            .SetProperty(s => EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty), true));
        _context.ChangeTracker.Clear();

        await FoldAsync(
            T.AddMinutes(130),
            Suspension("deleted", T.AddMinutes(60), suspended: true, clock: T.AddMinutes(90)),
            Suspension("suspend", T.AddMinutes(80), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddMinutes(100), (DateTime?)T.AddMinutes(120))]);
    }

    /// <summary>
    /// A resume that arrives late after a status whose span a person deleted writes no suspension for it, but still
    /// covers the stored suspended status after it: neither that one nor the deleted one adds a suspension.
    /// </summary>
    [Fact]
    public async Task ALateResumeAfterAStatusWhoseSpanWasDeleted_StillCoversTheSuspendedStatusAfterIt()
    {
        DeviceStatus Sent(string id, int sentAt, bool suspended, int clock) =>
            Suspension(id, T.AddMinutes(sentAt), suspended, clock: T.AddMinutes(clock));
        await FoldAsync(T.AddMinutes(120), Sent("deleted", 10, true, 40));
        await _context.StateSpans.ExecuteUpdateAsync(u => u
            .SetProperty(s => s.DeletedAt, T.AddMinutes(121))
            .SetProperty(s => EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty), true));
        _context.ChangeTracker.Clear();
        await FoldAsync(T.AddMinutes(122), Sent("b", 101, false, 100));
        await FoldAsync(T.AddMinutes(124), Sent("c", 0, false, 0));
        await FoldAsync(T.AddMinutes(126), Sent("d", 91, true, 120));
        await FoldAsync(T.AddMinutes(127), Sent("d", 91, true, 120), Sent("e", 0, false, 30));
        await FoldAsync(T.AddMinutes(129), Sent("f", 30, true, 30));
        var before = await SpansAsync(PumpModeState.Suspended);
        before.Should().Equal([(T.AddMinutes(120), (DateTime?)T.AddMinutes(122))]);

        await FoldAsync(T.AddMinutes(130), Sent("g", 30, false, 60), Sent("h", 20, false, 20));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(before);
    }

    /// <summary>
    /// A backfill that ended where a stored suspension starts. A later late resume cuts it, as it cuts one a resume
    /// ended, but an end a person set a minute before that suspension stays.
    /// </summary>
    [Theory]
    [InlineData(null, 60)]
    [InlineData(79, 79)]
    public async Task ALateResume_CutsABackfillThatEndedAtAStoredSuspension(int? endedByHandAt, int expectedEnd)
    {
        await FoldAsync(T.AddMinutes(120), Suspension("next", DayAhead.AddMinutes(80), suspended: true, clock: T.AddMinutes(80)));
        await FoldAsync(T.AddMinutes(121), Suspension("resume", T.AddMinutes(101), suspended: false, clock: DayAhead.AddMinutes(100)));
        await FoldAsync(
            T.AddMinutes(122),
            Suspension("suspend", T.AddMinutes(40), suspended: true),
            Suspension("resume-before", T.AddMinutes(30), suspended: false, clock: DayAhead.AddMinutes(30)));
        await FoldAsync(T.AddMinutes(123), Suspension("resume-ahead", T.AddMinutes(80), suspended: false, clock: DayAhead.AddMinutes(80)));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(40), (DateTime?)T.AddMinutes(80)), (T.AddMinutes(80), (DateTime?)T.AddMinutes(121))]);
        if (endedByHandAt is { } byHand)
            await EndByHandAsync(T.AddMinutes(40), T.AddMinutes(byHand));

        await FoldAsync(T.AddMinutes(130), Suspension("late-resume", T.AddMinutes(60), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(40), (DateTime?)T.AddMinutes(expectedEnd)), (T.AddMinutes(80), (DateTime?)T.AddMinutes(121))]);
    }

    /// <summary>
    /// A late resume inside a backfill that ended at a stored suspension the read of the spans around it leaves out:
    /// one of another source, or one after more spans of the pump's modes than that read takes. It cuts the backfill.
    /// </summary>
    [Theory]
    [InlineData("other", 0)]
    [InlineData("openaps://test", PumpModeSpanClock.FollowingRead + 1)]
    public async Task ALateResume_CutsABackfillThatEndedAtASuspensionPastItsRead(string source, int modesBetween)
    {
        await StoreSnapshotAsync(T.AddMinutes(40), "suspended", T.AddMinutes(40), clock: null);
        for (var i = 0; i < modesBetween; i++)
        {
            await StoreSpanAsync(
                T.AddMinutes(61 + i), $"mode-{i}", i % 2 == 0 ? PumpModeState.Automatic : PumpModeState.Manual,
                T.AddMinutes(61 + i), source);
        }

        await StoreEndedSpanAsync(T.AddMinutes(90), "between", T.AddMinutes(80), T.AddMinutes(90), source);
        await FoldAsync(T.AddMinutes(100), Suspension("resume", T.AddMinutes(100), suspended: false));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(40), (DateTime?)T.AddMinutes(80)), (T.AddMinutes(80), (DateTime?)T.AddMinutes(90))]);

        await FoldAsync(T.AddMinutes(130), Suspension("late-resume", T.AddMinutes(60), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(40), (DateTime?)T.AddMinutes(60)), (T.AddMinutes(80), (DateTime?)T.AddMinutes(90))]);
    }

    /// <summary>
    /// A suspended status inside a suspension that a resume with a fast pump clock ended when it arrived. After a late
    /// resume cuts that suspension, the backfill from the status runs to its own resume, not to the end of the cut one.
    /// </summary>
    [Fact]
    public async Task AResume_BackfillsPastTheEndOfASuspensionItsUploadCut()
    {
        await FoldAsync(
            T.AddMinutes(61),
            Suspension("suspend", T.AddMinutes(10), suspended: true),
            Suspension("fast-resume", T.AddMinutes(40), suspended: false, clock: T.AddMinutes(70)),
            Suspension("suspend-again", T.AddMinutes(60), suspended: true));

        await FoldAsync(
            T.AddMinutes(81),
            Suspension("late-resume", T.AddMinutes(20), suspended: false),
            Suspension("resume", T.AddMinutes(80), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(10), (DateTime?)T.AddMinutes(20)), (T.AddMinutes(60), (DateTime?)T.AddMinutes(80))]);
    }

    /// <summary>
    /// One upload from a pump whose clock moves. A backfill ends only at a stored suspension, so the one the last
    /// resume opens runs over the suspension of the same upload it is dated before.
    /// </summary>
    [Fact]
    public async Task AResume_PastASuspensionOfItsOwnUpload_BackfillsPastIt()
    {
        await FoldAsync(
            T.AddMinutes(120),
            Suspension("suspend", T.AddMinutes(20), suspended: true),
            Suspension("resume", T.AddMinutes(25), suspended: false, clock: T.AddMinutes(40)),
            Suspension("suspend-again", T.AddMinutes(30), suspended: true),
            Suspension("clock-back", T.AddMinutes(45), suspended: true, clock: T.AddMinutes(15)),
            Suspension("resume-again", T.AddMinutes(65), suspended: false, clock: T));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(15), (DateTime?)T.AddMinutes(65)), (T.AddMinutes(20), (DateTime?)T.AddMinutes(40))]);
    }

    /// <summary>
    /// A resume backfills from a suspend whose span a person deleted, and the store refuses that span, so it does not
    /// end the next backfill of the upload.
    /// </summary>
    [Fact]
    public async Task AResume_PastASuspensionAPersonDeleted_BackfillsPastIt()
    {
        await FoldAsync(T.AddMinutes(41), Suspension("deleted", T.AddMinutes(40), suspended: true));
        await _context.StateSpans.ExecuteUpdateAsync(u => u
            .SetProperty(s => s.DeletedAt, T.AddMinutes(41))
            .SetProperty(s => EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty), true));
        _context.ChangeTracker.Clear();
        await FoldAsync(T.AddMinutes(51), Suspension("repeated", T.AddMinutes(50), suspended: true));

        await FoldAsync(
            T.AddMinutes(71),
            Suspension("resume", T.AddMinutes(50), suspended: false),
            Suspension("clock-back", T.AddMinutes(60), suspended: true, clock: T.AddMinutes(30)),
            Suspension("resume-ahead", DayAhead.AddMinutes(70), suspended: false, clock: T.AddMinutes(70)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddMinutes(30), (DateTime?)T.AddMinutes(70))]);
    }

    /// <summary>
    /// A late suspend and resume, during an open suspension the pump dates before them. The backfill ends no suspension
    /// before it, so a status that repeats the open one opens nothing.
    /// </summary>
    [Fact]
    public async Task AResume_DuringAnOpenSuspension_BackfillsWithoutEndingIt()
    {
        await FoldAsync(T.AddMinutes(120), Suspension("open", T.AddMinutes(61), suspended: true, clock: T.AddMinutes(30)));

        await FoldAsync(
            T.AddMinutes(121),
            Suspension("repeated", T.AddMinutes(60), suspended: true),
            Suspension("late-suspend", T.AddMinutes(40), suspended: true),
            Suspension("late-resume", T.AddMinutes(50), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(30), (DateTime?)T.AddMinutes(40)), (T.AddMinutes(40), (DateTime?)T.AddMinutes(50))]);
    }

    /// <summary>
    /// A late suspend the store ends at a stored suspension whose source was ahead, uploaded with a resume that ends
    /// that one at its own start. The late one is then open again, and the same resume ends it.
    /// </summary>
    [Fact]
    public async Task AResume_EndsASuspensionReleasedByTheOneItEndsAtItsStart()
    {
        await FoldAsync(T.AddMinutes(61), Suspension("ahead", T.AddMinutes(59), suspended: true, clock: T.AddMinutes(90)));
        await FoldAsync(T.AddMinutes(72), Suspension("next", T.AddMinutes(30), suspended: true, clock: T.AddMinutes(60)));

        await FoldAsync(
            T.AddMinutes(74),
            Suspension("resume", T.AddMinutes(60), suspended: false),
            Suspension("late-suspend", T.AddMinutes(10), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T.AddMinutes(10), (DateTime?)T.AddMinutes(60)),
            (T.AddMinutes(60), (DateTime?)T.AddMinutes(60)),
            (T.AddMinutes(90), (DateTime?)T.AddMinutes(90)),
        ]);
    }

    /// <summary>
    /// A resume the pump dates before a suspension of the pump that ended when the resume arrived, after a
    /// suspended status that opened no suspension. That suspension starts after the resume's time, so it does not
    /// hold it, and the resume backfills the suspension from that status.
    /// </summary>
    [Fact]
    public async Task AResume_DatedBeforeASuspensionEndingAtItsArrival_BackfillsTheSuspension()
    {
        await StoreSnapshotAsync(T, "suspended", T, clock: null);
        await StoreEndedSpanAsync(T.AddMinutes(1), "after", T.AddMinutes(20), T.AddMinutes(40));

        await FoldAsync(T.AddMinutes(40), Suspension("resume", T.AddMinutes(35), suspended: false, clock: T.AddMinutes(10)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T, (DateTime?)T.AddMinutes(10)), (T.AddMinutes(20), (DateTime?)T.AddMinutes(40))]);
    }

    /// <summary>
    /// A suspension ends where its resume took effect, dated by the pump before it opened but sent after its
    /// status, and a person then shortens it. A suspended status the pump dates inside it, sent after its end,
    /// arrives late. It took effect after that end, so it opens a suspension from when it was sent.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideASuspensionShortenedByHand_SentAfterItsEnd_OpensWhenSent()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1)));
        await FoldAsync(T.AddMinutes(10), Suspension("suspend", T.AddMinutes(10), suspended: true, clock: T.AddMinutes(10)));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(5)));
        await EndByHandAsync(T.AddMinutes(10), T.AddMinutes(25));

        await FoldAsync(T.AddMinutes(60), Suspension("suspend-late", T.AddMinutes(40), suspended: true, clock: T.AddMinutes(15)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(10), (DateTime?)T.AddMinutes(25)), (T.AddMinutes(40), (DateTime?)null)]);
    }

    /// <summary>
    /// The same, with the person ending that suspension at the time the suspended status was sent. The status took
    /// effect at that end, not inside the suspension, so it opens a suspension from then.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideASuspensionEndedByHandWhenItWasSent_OpensAtThatEnd()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1)));
        await FoldAsync(T.AddMinutes(10), Suspension("suspend", T.AddMinutes(10), suspended: true, clock: T.AddMinutes(10)));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(5)));
        await EndByHandAsync(T.AddMinutes(10), T.AddMinutes(40));

        await FoldAsync(T.AddMinutes(60), Suspension("suspend-late", T.AddMinutes(40), suspended: true, clock: T.AddMinutes(15)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddMinutes(10), (DateTime?)T.AddMinutes(40)), (T.AddMinutes(40), (DateTime?)null)]);
    }

    /// <summary>
    /// A delivering status dated a day ahead ends a suspension another writer stored when it arrived. A suspended
    /// status dated inside that suspension arrives late. The only resume after it is the one that ended that
    /// suspension, so it opens nothing, and nothing runs to the day ahead.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideASuspensionADayAheadResumeEnded_OpensNothing()
    {
        await FoldAsync(T.AddHours(-2), Suspension("before", T.AddHours(-2), suspended: false));
        await StoreEndedSpanAsync(T, "other-suspension", T.AddHours(-1), T, source: "other");
        await FoldAsync(T, Suspension("resume-ahead", DayAhead, suspended: false));

        await FoldAsync(T.AddMinutes(60), Suspension("suspend-late", T.AddMinutes(-30), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddHours(-1), (DateTime?)T)]);
    }

    /// <summary>
    /// A suspended status dated inside a suspension another writer stored, which a stored delivering status ended,
    /// arrives late with its own resume dated a day ahead. The late suspension runs from that end until that resume
    /// arrived, not a day ahead.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_WithItsOwnResumeDatedADayAhead_EndsWhenThatArrived()
    {
        await FoldAsync(T.AddHours(-2), Suspension("before", T.AddHours(-2), suspended: false));
        await StoreEndedSpanAsync(T.AddMinutes(-50), "other-suspension", T.AddHours(-1), T.AddMinutes(-50), source: "other");
        await FoldAsync(T.AddMinutes(-50), Suspension("delivering", T.AddMinutes(-50), suspended: false));

        await FoldAsync(T,
            Suspension("suspend-late", T.AddMinutes(-55), suspended: true),
            Suspension("resume-ahead", DayAhead, suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T.AddHours(-1), (DateTime?)T.AddMinutes(-50)), (T.AddMinutes(-50), (DateTime?)T)]);
    }

    /// <summary>
    /// A suspension ends where its resume took effect, dated by the pump before it opened but sent after its
    /// status. A suspended status the pump dates inside it, sent before both, arrives late. It moves past that
    /// suspension, and no resume dated after it follows, so it opens nothing.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_SentBeforeASuspensionAnOvertakenResumeEnded_OpensNothing()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1)));
        await FoldAsync(T.AddMinutes(10), Suspension("suspend", T.AddMinutes(10), suspended: true, clock: T.AddMinutes(10)));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(30), suspended: false, clock: T.AddMinutes(5)));

        await FoldAsync(T.AddMinutes(60), Suspension("suspend-late", T.AddMinutes(5), suspended: true, clock: T.AddMinutes(15)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddMinutes(10), (DateTime?)T.AddMinutes(30))]);
    }

    /// <summary>
    /// A resume after a suspended status that opened no suspension backfills one from that status, though a span of
    /// another pump mode holds the resume's time: only a suspension holding it stops the backfill.
    /// </summary>
    [Fact]
    public async Task AResume_InsideASpanOfAnotherMode_BackfillsTheSuspension()
    {
        await StoreSnapshotAsync(T, "suspended", T, clock: null);
        _clock.AdjustTime(new DateTimeOffset(T.AddMinutes(1)));
        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Automatic.ToString(),
            StartTimestamp = T.AddMinutes(-30),
            EndTimestamp = T.AddMinutes(30),
            Source = "other",
            OriginalId = "automatic",
        }, WriteOrigin.Live);

        await FoldAsync(T.AddMinutes(10), Suspension("resume", T.AddMinutes(10), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T, (DateTime?)T.AddMinutes(10))]);
    }

    /// <summary>
    /// A resume after a suspended status that opened no suspension, dated where an ended suspension starts, is not
    /// inside it, so it backfills the suspension from that status.
    /// </summary>
    [Fact]
    public async Task AResume_WhereAnEndedSuspensionStarts_BackfillsTheSuspension()
    {
        await StoreSnapshotAsync(T, "suspended", T, clock: null);
        await StoreEndedSpanAsync(T.AddMinutes(1), "other-suspension", T.AddMinutes(10), T.AddMinutes(20), source: "other");

        await FoldAsync(T.AddMinutes(10), Suspension("resume", T.AddMinutes(10), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T, (DateTime?)T.AddMinutes(10)), (T.AddMinutes(10), (DateTime?)T.AddMinutes(20))]);
    }

    /// <summary>
    /// A suspended status sent before the status that opened a suspension, whose pump clock dates it inside that
    /// suspension after its resume, arrives late. It opens no suspension over the newer one.
    /// </summary>
    [Fact]
    public async Task AnOlderSuspendArrivingLate_InsideANewerSuspensionThatEnded_OpensNothing()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false, clock: T.AddHours(-1)));
        await FoldAsync(T.AddMinutes(60), Suspension("suspend", T.AddMinutes(60), suspended: true, clock: T.AddMinutes(60)));
        await FoldAsync(T.AddMinutes(120), Suspension("resume", T.AddMinutes(120), suspended: false, clock: T.AddMinutes(120)));

        await FoldAsync(T.AddMinutes(150), Suspension("suspend-late", T.AddMinutes(30), suspended: true, clock: T.AddMinutes(90)));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddMinutes(60), (DateTime?)T.AddMinutes(120))]);
    }

    /// <summary>
    /// A suspended status arrives late, dated inside a suspension another writer stored and ended, with no status
    /// after it. No record the fold reads ended that one, so its end may be a person's, and the late status opens
    /// nothing.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideAnEndedSuspensionAnotherWriterStored_OpensNothing()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await StoreEndedSpanAsync(T.AddMinutes(60), "other-suspension", T, T.AddMinutes(60), source: "other");

        await FoldAsync(T.AddMinutes(90), Suspension("suspend-late", T.AddMinutes(30), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T, (DateTime?)T.AddMinutes(60))]);
    }

    /// <summary>
    /// A suspended status arrives late, dated inside a suspension another writer stored and ended, before the
    /// stored delivering status after it. No record the fold reads ended that one, so the late status opens nothing.
    /// </summary>
    [Fact]
    public async Task ALateSuspend_InsideAnEndedSuspensionAnotherWriterStored_BeforeTheNextStatus_OpensNothing()
    {
        await FoldAsync(T, Suspension("delivering", T, suspended: false));
        await FoldAsync(T.AddMinutes(30), Suspension("delivering-again", T.AddMinutes(30), suspended: false));
        await StoreEndedSpanAsync(T.AddMinutes(31), "other-suspension", T.AddMinutes(10), T.AddMinutes(20), source: "other");

        await FoldAsync(T.AddMinutes(40), Suspension("suspend-late", T.AddMinutes(15), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal([(T.AddMinutes(10), (DateTime?)T.AddMinutes(20))]);
    }

    /// <summary>
    /// A suspended status arrives late, before a stored delivering status, with a suspension another writer
    /// stored and ended between them. Its suspension ends no later than where that one starts.
    /// </summary>
    [Fact]
    public async Task ALateSuspendBeforeAStoredResume_WithAnEndedSuspensionBetween_DoesNotOverlapIt()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T.AddMinutes(60), Suspension("delivering", T.AddMinutes(60), suspended: false));
        await StoreEndedSpanAsync(T.AddMinutes(61), "other-suspension", T.AddMinutes(30), T.AddMinutes(40), source: "other");

        await FoldAsync(T.AddMinutes(90), Suspension("suspend-late", T, suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T, (DateTime?)T.AddMinutes(30)), (T.AddMinutes(30), (DateTime?)T.AddMinutes(40))]);
    }

    /// <summary>
    /// A late upload holds two delivering statuses dated inside a suspension a status resumed. The suspension ends at
    /// the first, and the suspended status stored after them opens one that ends at that resume.
    /// </summary>
    [Fact]
    public async Task TwoLateDeliveringStatuses_InsideASuspensionAStatusResumed_CutItAtTheFirst()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        foreach (var minute in new[] { 0, 5, 10, 20, 25 })
            await FoldAsync(T.AddMinutes(minute), Suspension($"suspended-{minute}", T.AddMinutes(minute), suspended: true));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(30), suspended: false));

        await FoldAsync(
            T.AddMinutes(40),
            Suspension("late-12", T.AddMinutes(12), suspended: false),
            Suspension("late-15", T.AddMinutes(15), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T, (DateTime?)T.AddMinutes(12)), (T.AddMinutes(20), (DateTime?)T.AddMinutes(30))]);
    }

    /// <summary>
    /// A late upload holds a resume, a suspend and a resume, all dated inside a suspension the store ended at the
    /// next one. The first resume cuts it, and the suspension the suspend opens ends at the second resume.
    /// </summary>
    [Fact]
    public async Task ALateResumeSuspendAndResume_InsideASuspensionTheStoreEnded_EachTakeEffect()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));
        await StoreEndedSpanAsync(T.AddMinutes(61), "next", T.AddMinutes(60), T.AddMinutes(90), source: "other");

        await FoldAsync(
            T.AddMinutes(100),
            Suspension("resume-late", T.AddMinutes(10), suspended: false),
            Suspension("suspend-late", T.AddMinutes(20), suspended: true),
            Suspension("resume-late-again", T.AddMinutes(30), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T, (DateTime?)T.AddMinutes(10)), (T.AddMinutes(20), (DateTime?)T.AddMinutes(30)),
            (T.AddMinutes(60), (DateTime?)T.AddMinutes(90)),
        ]);
    }

    /// <summary>
    /// A late upload holds a suspend, a resume and a suspend, with a suspension another writer ended between the
    /// first suspend and the resume. The store ends the first suspension where that one starts, so the second suspend
    /// opens its own.
    /// </summary>
    [Fact]
    public async Task ALateSuspendResumeAndSuspend_AroundASuspensionAnotherWriterEnded_OpenTheSecond()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await StoreEndedSpanAsync(T, "other-suspension", T.AddMinutes(20), T.AddMinutes(30), source: "other");

        await FoldAsync(
            T.AddMinutes(100),
            Suspension("suspend-late", T.AddMinutes(10), suspended: true),
            Suspension("resume-late", T.AddMinutes(40), suspended: false),
            Suspension("suspend-late-again", T.AddMinutes(50), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T.AddMinutes(10), (DateTime?)T.AddMinutes(20)), (T.AddMinutes(20), (DateTime?)T.AddMinutes(30)),
            (T.AddMinutes(50), (DateTime?)null),
        ]);
    }

    /// <summary>Sets the end of the suspension starting at <paramref name="start"/> as a person does, by its id.</summary>
    private async Task EndByHandAsync(DateTime start, DateTime end)
    {
        var span = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
            .Single(s => s.State == PumpModeState.Suspended.ToString() && s.StartTimestamp == start);
        span.EndTimestamp = end;
        (await _spans.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live)).Should().NotBeNull();
    }

    /// <summary>
    /// Stores an ended suspension of the pump's device, arriving at <paramref name="arrivedAt"/>, written apart
    /// from the fold.
    /// </summary>
    private async Task StoreEndedSpanAsync(
        DateTime arrivedAt, string id, DateTime start, DateTime end, string source = "openaps://test")
    {
        _clock.AdjustTime(new DateTimeOffset(arrivedAt));
        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = start,
            EndTimestamp = end,
            Source = source,
            OriginalId = id,
        }, WriteOrigin.Live);
    }

    /// <summary>
    /// A switch to Manual dated 12:45 arrives before the switch to Automatic dated 12:30 that comes before it.
    /// The switch to Automatic ends Manual, and the switch after it is folded again against it, so Manual opens
    /// again at 12:45.
    /// </summary>
    [Fact]
    public async Task AModeStoredBeforeTheLateSwitchBeforeIt_OpensWhenTheSwitchArrives()
    {
        await FoldAsync(T.AddHours(-1), Mode("auto", T.AddHours(-1), PumpModeState.Automatic));
        await FoldAsync(T, Mode("manual", T, PumpModeState.Manual));
        await FoldAsync(T.AddMinutes(46), Mode("manual-again", T.AddMinutes(45), PumpModeState.Manual));
        var late = (GroupedDecomposition)await FoldAsync(
            T.AddMinutes(50), Mode("auto-late", T.AddMinutes(30), PumpModeState.Automatic));

        (await ModeSpansAsync()).Should().BeEquivalentTo(
        [
            ("Automatic", T.AddHours(-1), (DateTime?)T),
            ("Manual", T, (DateTime?)T.AddMinutes(30)),
            ("Automatic", T.AddMinutes(30), (DateTime?)T.AddMinutes(45)),
            ("Manual", T.AddMinutes(45), (DateTime?)null),
        ]);
        var written = late.CreatedRecords.Concat(late.UpdatedRecords).OfType<StateSpan>().ToList();
        written.Should().Contain(s => s.StartTimestamp == T.AddMinutes(45), "the switch after the late one is folded again");
        written.Select(late.GroupOf).Should().AllBeEquivalentTo(
            (Guid?)late.Groups.Single(), "the late switch made every span of its upload change");
    }

    /// <summary>
    /// An upload holds a late resume dated inside a stored suspension and a newer suspend after the stored resume.
    /// The suspension the stored status after the late resume opens ends at the stored resume; the newer suspend
    /// opens after that resume and stays open.
    /// </summary>
    [Fact]
    public async Task ALateResumeUploadedWithANewerSuspend_EndsOnlyTheSuspensionOpenedInsideTheCut()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));
        await FoldAsync(T.AddMinutes(60), Suspension("still", T.AddMinutes(60), suspended: true));
        await FoldAsync(T.AddMinutes(90), Suspension("resume", T.AddMinutes(90), suspended: false));

        await FoldAsync(
            T.AddMinutes(100),
            Suspension("resume-late", T.AddMinutes(30), suspended: false),
            Suspension("suspend-new", T.AddMinutes(100), suspended: true));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T, (DateTime?)T.AddMinutes(30)),
            (T.AddMinutes(60), (DateTime?)T.AddMinutes(90)),
            (T.AddMinutes(100), (DateTime?)null),
        ]);
    }

    /// <summary>
    /// A late resume dated inside two overlapping stored suspensions, each ended by a record, cuts both: one ended
    /// by the status that resumed it, the other by the store at a later suspension. The suspension the stored
    /// status after it opens ends at the earlier of their stored ends, so it never runs past either.
    /// </summary>
    [Fact]
    public async Task ALateResumeInsideOverlappingSuspensions_EndsTheOneItOpensAtTheEarlierStoredEnd()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));
        await FoldAsync(T.AddMinutes(15), Suspension("still", T.AddMinutes(15), suspended: true));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(30), suspended: false));
        await StoreSpanAsync(T.AddMinutes(31), "inside", PumpModeState.Suspended, T.AddMinutes(10));
        await StoreEndedSpanAsync(T.AddMinutes(32), "next", T.AddMinutes(20), T.AddMinutes(25), source: "other");

        await FoldAsync(T.AddMinutes(40), Suspension("resume-late", T.AddMinutes(12), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T, (DateTime?)T.AddMinutes(12)), (T.AddMinutes(10), (DateTime?)T.AddMinutes(12)),
            (T.AddMinutes(15), (DateTime?)T.AddMinutes(20)), (T.AddMinutes(20), (DateTime?)T.AddMinutes(25)),
        ]);
    }

    /// <summary>
    /// A late resume dated inside a suspension a later status resumed, with a status still suspended between them:
    /// the fold reads the resume past that status, so it knows a record ended the suspension and cuts it, and the
    /// status between opens a suspension ending at that resume.
    /// </summary>
    [Fact]
    public async Task ALateResume_InsideASuspensionAStatusResumedPastTheNextStatus_CutsIt()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));
        await FoldAsync(T.AddMinutes(15), Suspension("still", T.AddMinutes(15), suspended: true));
        await FoldAsync(T.AddMinutes(20), Suspension("still-again", T.AddMinutes(20), suspended: true));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(30), suspended: false));

        await FoldAsync(T.AddMinutes(40), Suspension("resume-late", T.AddMinutes(12), suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [(T, (DateTime?)T.AddMinutes(12)), (T.AddMinutes(15), (DateTime?)T.AddMinutes(30))]);
    }

    /// <summary>
    /// Two late resumes in one upload, each dated inside a suspension a status resumed past the next status, read
    /// the first delivering status after them in one read.
    /// </summary>
    [Fact]
    public async Task TwoLateResumesInsideEndedSuspensions_ReadTheStatusesAfterThemOnce()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));
        await FoldAsync(T.AddMinutes(15), Suspension("still", T.AddMinutes(15), suspended: true));
        await FoldAsync(T.AddMinutes(30), Suspension("resume", T.AddMinutes(30), suspended: false));
        await FoldAsync(T.AddMinutes(60), Suspension("suspend-next", T.AddMinutes(60), suspended: true));
        await FoldAsync(T.AddMinutes(75), Suspension("still-next", T.AddMinutes(75), suspended: true));
        await FoldAsync(T.AddMinutes(90), Suspension("resume-next", T.AddMinutes(90), suspended: false));
        _pumpCalls.Clear();

        await FoldAsync(
            T.AddMinutes(100),
            Suspension("resume-late", T.AddMinutes(10), suspended: false),
            Suspension("resume-next-late", T.AddMinutes(70), suspended: false));

        _pumpCalls.Count(c => c.Name == nameof(IPumpSnapshotRepository.GetFirstDeliveringAfterAsync)).Should().Be(1);
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            (T, (DateTime?)T.AddMinutes(10)), (T.AddMinutes(15), (DateTime?)T.AddMinutes(30)),
            (T.AddMinutes(60), (DateTime?)T.AddMinutes(70)), (T.AddMinutes(75), (DateTime?)T.AddMinutes(90)),
        ]);
    }

    /// <summary>
    /// A late status that does not resume inside an ended suspension reads no status after it: one still
    /// suspended dated inside a suspension another writer ended, or a resume dated at its start.
    /// </summary>
    [Theory]
    [InlineData(true, 45)]
    [InlineData(false, 30)]
    public async Task ALateStatusNotResumingInsideAnEndedSuspension_ReadsNoStatusAfterIt(bool stillSuspended, int minute)
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        await FoldAsync(T, Suspension("suspend", T, suspended: true));
        await StoreEndedSpanAsync(T.AddMinutes(61), "other-suspension", T.AddMinutes(30), T.AddMinutes(60), source: "other");
        _pumpCalls.Clear();

        await FoldAsync(T.AddMinutes(90), Suspension("late", T.AddMinutes(minute), suspended: stillSuspended));

        _pumpCalls.Should().NotContain(c => c.Name == nameof(IPumpSnapshotRepository.GetFirstDeliveringAfterAsync));
    }

    /// <summary>
    /// An upload reads the first suspension after each status that suspends the pump, and after no status that
    /// keeps it delivering or keeps it suspended.
    /// </summary>
    [Fact]
    public async Task AnUpload_ReadsTheFirstSuspensionAfterOnlyItsSuspends()
    {
        await FoldAsync(T.AddHours(-1), Suspension("before", T.AddHours(-1), suspended: false));
        _spanCalls.Clear();

        await FoldAsync(
            T.AddMinutes(30),
            Suspension("delivering", T, suspended: false),
            Suspension("suspend", T.AddMinutes(10), suspended: true),
            Suspension("still", T.AddMinutes(20), suspended: true));

        _spanCalls.Where(c => c.Name == nameof(IStateSpanService.GetStateSpansKeyedOrEndingPastClampAsync))
            .Select(c => c.Args![3]).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new[] { T.AddMinutes(10) });
    }

    /// <summary>
    /// A status whose pump clock jumped opens a suspension past a resume sent after it, and the next stored status
    /// repeats the suspension, so no resume ends it. Once the next live status says delivering, the span ends where the
    /// stored statuses sent since its own first say delivering, which is its start, found in one read.
    /// </summary>
    [Fact]
    public async Task AStatusWhosePumpClockJumped_PastAResumeSentAfterIt_EndsWhereTheStoredStatusesSayDelivering()
    {
        await LeaveASuspensionOpenAsync();
        PairReads.Should().Be(0);

        await FoldAsync(T.AddMinutes(130), Sent("live", 130, suspended: false));
        PairReads.Should().Be(1);
        await FoldAsync(T.AddMinutes(7000), Sent("next", 7000, suspended: true));
        await FoldAsync(T.AddMinutes(7030), Sent("next-resume", 7030, suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
        [
            .. EndedBeforeTheOpenOne,
            (T.AddMinutes(101), (DateTime?)T.AddMinutes(101)), (T.AddMinutes(7000), (DateTime?)T.AddMinutes(7030)),
        ]);
        PairReads.Should().Be(1, "only a suspension about to end is worth a read");
    }

    private int PairReads => _pumpCalls.Count(c => c.Name == nameof(IPumpSnapshotRepository.GetPageAfterAsync));

    /// <summary>
    /// The status that opens the suspension arrives after statuses sent later that say delivering. Those end it, not the
    /// status that arrives with it or after it, and the span belongs to a status of the upload that ended it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeliveringStatusesStoredBeforeALateSuspend_EndIt_HoweverTheLastOnesAreSplit(bool oneBatch)
    {
        await StoreTheJumpsAsync();
        foreach (var minute in new[] { 130, 140, 150 })
            await FoldAsync(T.AddMinutes(minute), Sent($"live-{minute}", minute, suspended: false));
        var late = Sent("h", 61, true, clock: 71);
        var newest = Sent("newest", 605, suspended: false);

        V4Models.DecompositionResult result;
        if (oneBatch)
        {
            result = await FoldAsync(T.AddMinutes(605), late, newest);
        }
        else
        {
            await FoldAsync(T.AddMinutes(600), late);
            result = await FoldAsync(T.AddMinutes(605), newest);
        }

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [.. EndedBeforeTheOpenOne, (T.AddMinutes(101), (DateTime?)T.AddMinutes(101))]);
        var decomposition = result.Should().BeOfType<DeviceStatusDecomposition>().Subject;
        var stored = decomposition.StoredRecords.OfType<V4Models.PumpSnapshot>().Select(p => p.CorrelationId ?? Guid.Empty);
        decomposition.SpanOwners.Values.Should().NotBeEmpty().And.BeSubsetOf(stored);
    }

    [Fact]
    public async Task ALateSuspendSentWithADeliveringStatus_EndsAtTheNextDeliveringStatus()
    {
        await LeaveALateSuspendOpenAsync();

        await FoldAsync(T.AddMinutes(70), Sent("live", 70, suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal((T, (DateTime?)T.AddMinutes(70)));
    }

    /// <summary>A backlog in one upload ends the suspension where the same statuses one by one do.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeliveringStatuses_EndTheOpenSuspensionAtTheFirstOfThem(bool oneBatch)
    {
        await LeaveALateSuspendOpenAsync();
        DeviceStatus[] statuses =
            [Sent("one", 70, suspended: false), Sent("two", 80, suspended: false), Sent("three", 600, suspended: false)];

        if (oneBatch)
        {
            await FoldAsync(T.AddMinutes(600), statuses);
        }
        else
        {
            foreach (var status in statuses)
                await FoldAsync(DateTime.UnixEpoch.AddMilliseconds(status.Mills), status);
        }

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            (T, (DateTime?)T.AddMinutes(70)));
        WritesNoSpan(await FoldAsync(T.AddMinutes(601), statuses));
    }

    /// <summary>
    /// The pump clock goes back between the first delivering status and the second. The first still ends the suspension,
    /// since the pump did not say delivering before it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeliveringStatusesWhosePumpClockGoesBack_EndTheOpenSuspensionAtTheFirstOfThem(bool oneBatch)
    {
        await LeaveALateSuspendOpenAsync();
        DeviceStatus[] statuses =
        [
            Sent("one", 70, suspended: false), Sent("two", 80, suspended: false, clock: 10),
            Sent("three", 90, suspended: false, clock: 20),
        ];

        if (oneBatch)
        {
            await FoldAsync(T.AddMinutes(90), statuses);
        }
        else
        {
            foreach (var status in statuses)
                await FoldAsync(DateTime.UnixEpoch.AddMilliseconds(status.Mills), status);
        }

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal((T, (DateTime?)T.AddMinutes(70)));
    }

    /// <summary>
    /// The first delivering status has a pump clock ahead, and the clock then goes behind. In one upload the first gives an
    /// end after the second was sent, so the second ends the suspension, but not before it was sent. Alone, the first ends it on arrival.
    /// </summary>
    [Theory]
    [InlineData(true, 75)]
    [InlineData(false, 70)]
    public async Task DeliveringStatusesWhosePumpClockGoesFromAheadToBehind_EndNoSuspensionBeforeOneWasSent(bool oneBatch, int end)
    {
        await LeaveALateSuspendOpenAsync();
        DeviceStatus[] statuses =
        [
            Sent("one", 70, suspended: false, clock: 77), Sent("two", 75, suspended: false, clock: 15),
            Sent("three", 80, suspended: false),
        ];

        if (oneBatch)
        {
            await FoldAsync(T.AddMinutes(80), statuses);
        }
        else
        {
            foreach (var status in statuses)
                await FoldAsync(DateTime.UnixEpoch.AddMilliseconds(status.Mills), status);
        }

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal((T, (DateTime?)T.AddMinutes(end)));
    }

    /// <summary>
    /// A status at 70 does not say whether the pump is suspended. The delivering ones on either side of it are in a row
    /// without it, as one sent with it is.
    /// </summary>
    [Theory]
    [InlineData(false, 80)]
    [InlineData(true, 70)]
    public async Task AStoredStatusThatDoesNotSay_IsPassedOver(bool besideADeliveringOne, int end)
    {
        await LeaveALateSuspendOpenAsync();
        if (besideADeliveringOne)
        {
            _clock.AdjustTime(new DateTimeOffset(T.AddMinutes(70)));
            await _pumps.BulkUpsertAsync(
            [
                new V4Models.PumpSnapshot
                {
                    LegacyId = "delivering",
                    Timestamp = T.AddMinutes(70),
                    Device = "openaps://test",
                    Suspended = false,
                    Clock = Iso(T.AddMinutes(70)),
                },
            ], WriteOrigin.Live);
        }

        await FoldAsync(T.AddMinutes(70), Sent("unset", 70, suspended: null));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal((T, (DateTime?)null));

        await FoldAsync(T.AddMinutes(80), Sent("two", 80, suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal((T, (DateTime?)T.AddMinutes(end)));
    }

    /// <summary>
    /// The replaced row started an hour late, by a misdated pump clock, and ended at 90. Moved with its start, that end is
    /// 30, sooner than the 70 the delivering statuses give. Not moved, it is later than theirs.
    /// </summary>
    [Theory]
    [InlineData(true, 30, false)]
    [InlineData(true, 30, true)]
    [InlineData(false, 70, false)]
    [InlineData(false, 70, true)]
    public async Task ADeliveringStatusFoldedAgain_KeepsTheSoonerEndOfTheReplacedRow_MovedAsItsStartMoved(
        bool moved, int end, bool expired)
    {
        var replaced = new StateSpan { EndTimestamp = T.AddMinutes(90) };
        if (expired)
            replaced.MarkExpired();
        var metadata = replaced.Metadata is null ? null : JsonSerializer.Serialize(replaced.Metadata);
        await LeaveALateSuspendOpenAsync();
        await FoldAsync(T.AddMinutes(70), Sent("one", 70, suspended: false));
        await _context.StateSpans.ExecuteUpdateAsync(u => u
            .SetProperty(s => s.StartTimestamp, T.AddMinutes(60))
            .SetProperty(s => s.EndTimestamp, T.AddMinutes(90))
            .SetProperty(s => s.MetadataJson, metadata)
            .SetProperty(s => s.DeletedAt, T.AddMinutes(100)));
        _context.ChangeTracker.Clear();
        _clock.AdjustTime(new DateTimeOffset(T.AddMinutes(101)));
        var opening = await _context.PumpSnapshots.AsNoTracking()
            .Where(p => p.Suspended == true || p.Timestamp == T.AddMinutes(61)).Select(p => p.Id).ToListAsync();
        var delivering = await _context.PumpSnapshots.AsNoTracking()
            .Where(p => p.Timestamp == T.AddMinutes(70)).Select(p => p.Id).ToListAsync();

        await _decomposer.ReplayPumpModesAsync(opening, WriteOrigin.Live, moved);
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal((T, (DateTime?)null));
        await _decomposer.ReplayPumpModesAsync(delivering, WriteOrigin.Live, moved);

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal((T, (DateTime?)T.AddMinutes(end)));
        var row = await _context.StateSpans.AsNoTracking().SingleAsync(s => s.State == nameof(PumpModeState.Suspended));
        StateSpanMapper.ToDomainModel(row).EndedByExpiry().Should().Be(
            expired || !moved, "the delivering statuses came an hour after the suspended one, so they do not say when the pump resumed");
    }

    public enum NotDeliveringTwice
    {
        /// <summary>The newest status does not say whether the pump is suspended.</summary>
        NewestUnset,

        /// <summary>The status has no pump.</summary>
        NoPump,

        /// <summary>The status arrives last, but its source sent another after it.</summary>
        NotTheNewest,

        /// <summary>The source dated the status a day ahead of its arrival, so its time gives no order.</summary>
        SentADayAhead,
    }

    [Theory]
    [InlineData(NotDeliveringTwice.NewestUnset)]
    [InlineData(NotDeliveringTwice.NoPump)]
    [InlineData(NotDeliveringTwice.NotTheNewest)]
    [InlineData(NotDeliveringTwice.SentADayAhead)]
    public async Task AnOpenSuspension_WithoutTwoStatusesInARowThatSayDelivering_StaysOpen(NotDeliveringTwice statuses)
    {
        await LeaveASuspensionOpenAsync();

        switch (statuses)
        {
            case NotDeliveringTwice.NewestUnset:
                await FoldAsync(T.AddMinutes(130), Sent("unset", 130, suspended: null));
                break;
            case NotDeliveringTwice.NoPump:
                await FoldAsync(T.AddMinutes(130), new DeviceStatus
                {
                    Id = "no-pump",
                    Mills = new DateTimeOffset(T.AddMinutes(130)).ToUnixTimeMilliseconds(),
                    Device = "openaps://test",
                });
                break;
            case NotDeliveringTwice.NotTheNewest:
                await FoldAsync(T.AddMinutes(131), Sent("late", 90, suspended: false));
                break;
            case NotDeliveringTwice.SentADayAhead:
                await FoldAsync(T.AddMinutes(130), Sent("ahead", 1570, suspended: false));
                break;
        }

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [.. EndedBeforeTheOpenOne, (T.AddMinutes(101), (DateTime?)null)]);
    }

    /// <summary>The stored statuses contradict the open suspension, and one that does not say changes nothing in that.</summary>
    [Theory]
    [InlineData(130)]
    [InlineData(140)]
    public async Task ADeliveringStatusSentWithOrAfterOneThatDoesNotSay_EndsTheOpenSuspension(int delivering)
    {
        await LeaveASuspensionOpenAsync();

        await FoldAsync(T.AddMinutes(130), Sent("unset", 130, suspended: null));
        await FoldAsync(T.AddMinutes(delivering), Sent("live", delivering, suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [.. EndedBeforeTheOpenOne, (T.AddMinutes(101), (DateTime?)T.AddMinutes(101))]);
    }

    [Theory]
    [InlineData(PumpSuspensionSpanKeys.DeviceEventPrefix + "suspend")]
    [InlineData("set-by-a-person")]
    [InlineData(null)]
    public async Task ASuspensionNoStatusOpened_StaysOpen_WhenStatusesSayDelivering(string? key)
    {
        await FoldAsync(T.AddMinutes(-5), Sent("before", -5, suspended: false));
        // Null: a loop-mode span a status opened, whose state a person changed to Suspended.
        key ??= PumpModeSpanKeys.Prefix + (await _pumps.GetAsync(null, null, null, null)).Single().Id;
        await StoreSpanAsync(T, key, PumpModeState.Suspended, T);

        await FoldAsync(T.AddMinutes(10), Sent("one", 10, suspended: false));
        await FoldAsync(T.AddMinutes(20), Sent("two", 20, suspended: false));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal((T, (DateTime?)null));
    }

    private static readonly (DateTime Start, DateTime? End)[] EndedBeforeTheOpenOne =
    [
        (T.AddMinutes(30), T.AddMinutes(51)), (T.AddMinutes(80), T.AddMinutes(81)), (T.AddMinutes(100), T.AddMinutes(101)),
    ];

    /// <summary>Leaves <see cref="EndedBeforeTheOpenOne"/> and a suspension open from minute 101, by a pump clock that jumped.</summary>
    private async Task LeaveASuspensionOpenAsync()
    {
        await StoreTheJumpsAsync();
        await FoldAsync(T.AddMinutes(123), Sent("h", 61, true, clock: 71));

        (await SpansAsync(PumpModeState.Suspended)).Should().Equal(
            [.. EndedBeforeTheOpenOne, (T.AddMinutes(101), (DateTime?)null)]);
    }

    /// <summary>The statuses <see cref="LeaveASuspensionOpenAsync"/> stores before the one that opens the suspension.</summary>
    private async Task StoreTheJumpsAsync()
    {
        await FoldAsync(T.AddMinutes(120), Sent("a", 80, true), Sent("b", 100, false), Sent("c", 30, true));
        await FoldAsync(T.AddMinutes(121), Sent("d", 101, false), Sent("e", 20, true, clock: 40));
        await FoldAsync(T.AddMinutes(122), Sent("f", 51, false), Sent("g", 81, false));
    }

    /// <summary>Leaves a suspension open from <see cref="T"/>, by a late suspend sent with a delivering status.</summary>
    private async Task LeaveALateSuspendOpenAsync()
    {
        await FoldAsync(T, Sent("first", 0, suspended: false));
        // The status with the lower id is the prior of the next one, and ids are ordered by the millisecond.
        await Task.Delay(5);
        await FoldAsync(T.AddMinutes(62), Sent("behind", 61, suspended: false, clock: 60), Sent("late", 0, suspended: true));
        (await SpansAsync(PumpModeState.Suspended)).Should().Equal((T, (DateTime?)null));
    }

    /// <summary>A status sent at minute <paramref name="sent"/>, whose pump reads <paramref name="clock"/> when one is given.</summary>
    private static DeviceStatus Sent(string id, int sent, bool? suspended, int? clock = null) =>
        Suspension(id, T.AddMinutes(sent), suspended, T.AddMinutes(clock ?? sent));

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>A status sent at <paramref name="sentAt"/>, whose pump reads <paramref name="clock"/> when one is given.</summary>
    private static DeviceStatus Suspension(string id, DateTime sentAt, bool? suspended, DateTime? clock = null) => new()
    {
        Id = id,
        Mills = new DateTimeOffset(sentAt).ToUnixTimeMilliseconds(),
        Device = "openaps://test",
        Pump = new PumpStatus
        {
            Manufacturer = "Insulet",
            Model = "Omnipod",
            Status = new PumpStatusDetails { Suspended = suspended },
            Clock = clock is { } at ? Iso(at) : null,
        },
    };

    private static DeviceStatus Mode(string id, DateTime sentAt, PumpModeState mode, DateTime? clock = null) => new()
    {
        Id = id,
        Mills = new DateTimeOffset(sentAt).ToUnixTimeMilliseconds(),
        Device = "carelink-connector",
        Pump = new PumpStatus
        {
            Manufacturer = "Medtronic",
            Model = "780G",
            PumpMode = mode.ToString(),
            Clock = clock is { } at ? Iso(at) : null,
        },
    };

    /// <summary>Decomposes <paramref name="statuses"/>, one batch, as it arrives at <paramref name="arrivedAt"/>.</summary>
    private async Task<V4Models.DecompositionResult> FoldAsync(DateTime arrivedAt, params DeviceStatus[] statuses)
    {
        _clock.AdjustTime(new DateTimeOffset(arrivedAt));
        return await _decomposer.DecomposeBatchAsync([.. statuses], null, WriteOrigin.Live);
    }

    private static void WritesNoSpan(V4Models.DecompositionResult result) =>
        result.CreatedRecords.Concat(result.UpdatedRecords).OfType<StateSpan>().Should().BeEmpty();

    /// <summary>Stores a pump snapshot arriving at <paramref name="arrivedAt"/> without folding it.</summary>
    private async Task StoreSnapshotAsync(
        DateTime arrivedAt, string id, DateTime timestamp, DateTime? clock, PumpModeState? mode = null)
    {
        _clock.AdjustTime(new DateTimeOffset(arrivedAt));
        await _pumps.BulkUpsertAsync(
        [
            new V4Models.PumpSnapshot
            {
                LegacyId = id,
                Timestamp = timestamp,
                Device = "openaps://test",
                Suspended = mode is null ? true : null,
                PumpMode = mode?.ToString(),
                Clock = clock is { } at ? Iso(at) : null,
            },
        ], WriteOrigin.Live);
    }

    private Task StoreSpanAsync(
        DateTime arrivedAt, string id, PumpModeState state, DateTime start, string source = "other") =>
        StoreSpanAsync(arrivedAt, id, state.ToString(), start, source);

    /// <summary>Stores an open pump-mode span arriving at <paramref name="arrivedAt"/>, written apart from the fold, as another source writes one.</summary>
    private async Task StoreSpanAsync(
        DateTime arrivedAt, string id, string state, DateTime start, string source = "other")
    {
        _clock.AdjustTime(new DateTimeOffset(arrivedAt));
        await _spans.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = state,
            StartTimestamp = start,
            Source = source,
            OriginalId = id,
        }, WriteOrigin.Live);
    }

    private async Task<List<(DateTime Start, DateTime? End)>> SpansAsync(PumpModeState state) =>
        [.. (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false))
            .Where(s => s.State == state.ToString())
            .Select(s => (s.StartTimestamp, s.EndTimestamp))];

    /// <summary>A double over <typeparamref name="T"/> that records each call and its arguments.</summary>
    public class RecordingCalls<T> : DispatchProxy where T : class
    {
        private T _inner = null!;
        private List<(string Name, object?[]? Args)> _calls = null!;

        public static T Over(T inner, List<(string Name, object?[]? Args)> calls) =>
            Over<RecordingCalls<T>>(inner, calls);

        protected static T Over<TProxy>(T inner, List<(string Name, object?[]? Args)> calls)
            where TProxy : RecordingCalls<T>
        {
            var proxy = Create<T, TProxy>();
            var recording = (TProxy)(object)proxy;
            recording._inner = inner;
            recording._calls = calls;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            _calls.Add((targetMethod!.Name, args));
            return targetMethod.Invoke(_inner, args);
        }
    }

    /// <summary>A span service that also records what each pump-mode read around observations returned.</summary>
    public class RecordingSpans : RecordingCalls<IStateSpanService>
    {
        private List<(int Following, IReadOnlyList<StateSpan> Read)> _reads = null!;

        public static IStateSpanService Over(
            IStateSpanService inner,
            List<(int Following, IReadOnlyList<StateSpan> Read)> reads,
            List<(string Name, object?[]? Args)> calls)
        {
            var proxy = Over<RecordingSpans>(inner, calls);
            ((RecordingSpans)(object)proxy)._reads = reads;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = base.Invoke(targetMethod, args);
            return targetMethod!.Name == nameof(IStateSpanService.GetStateSpansAroundPastClampAsync)
                && args![0] is StateSpanCategory.PumpMode
                    ? RecordAsync((Task<IReadOnlyList<StateSpan>>)result!, (int)args[4]!)
                    : result;
        }

        private async Task<IReadOnlyList<StateSpan>> RecordAsync(Task<IReadOnlyList<StateSpan>> read, int following)
        {
            var spans = await read;
            _reads.Add((following, spans));
            return spans;
        }
    }

    private async Task<List<(string? State, DateTime Start, DateTime? End)>> ModeSpansAsync() =>
        [.. (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false))
            .Where(s => s.State != PumpModeState.Suspended.ToString())
            .Select(s => (s.State, s.StartTimestamp, s.EndTimestamp))];
}
