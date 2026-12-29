using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// Statuses that do not say whether the pump is suspended, folded through the real store: they open and end no
/// suspension, until the last status that said suspended is more than <see cref="PumpSuspensionFold.Expiry"/> old
/// (<see cref="ReportedSuspensions"/>). Then any status ends it.
/// </summary>
[Trait("Category", "Unit")]
public class DeviceStatusDecomposerUnsetSuspendedTests : IDisposable
{
    private static readonly DateTime T = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private const int Hour = 60;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(T.AddDays(-1)));
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly StateSpanRepository _spans;
    private readonly DeviceStatusDecomposer _decomposer;
    private readonly List<(string Name, object?[]? Args)> _pumpCalls = [];
    private readonly List<(string Name, object?[]? Args)> _spanCalls = [];

    public DeviceStatusDecomposerUnsetSuspendedTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001")).WithClock(_clock);
        _context = _db.CreateContext();
        var contexts = new TestNocturneDbContextFactory(_context);
        var audit = new AuditContext { IsSystem = true };
        _spans = new StateSpanRepository(contexts, Mock.Of<IDuplicateLinker>(), audit, NullLogger<StateSpanRepository>.Instance);
        _decomposer = DeviceStatusDecomposerDoubles.Stored(
            contexts, audit,
            stateSpans: DeviceStatusDecomposerPumpModeClockTests.RecordingCalls<IStateSpanService>.Over(
                new StateSpanService(_spans, NullLogger<StateSpanService>.Instance), _spanCalls),
            time: _clock,
            pump: DeviceStatusDecomposerPumpModeClockTests.RecordingCalls<IPumpSnapshotRepository>.Over(
                new PumpSnapshotRepository(contexts, audit, NullLogger<PumpSnapshotRepository>.Instance), _pumpCalls));
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>How a status with a pump part leaves out whether the pump is suspended.</summary>
    public enum Unset
    {
        MissingValue,
        MissingStatus,
        EmptyPump,
    }

    public enum Uploads
    {
        One,
        Each,
        UnsetOnesLate,
        SuspendedOnesLate,
    }

    public static TheoryData<Unset, Uploads> UnsetInEveryUpload()
    {
        var data = new TheoryData<Unset, Uploads>();
        foreach (var unset in Enum.GetValues<Unset>())
        {
            foreach (var uploads in Enum.GetValues<Uploads>())
                data.Add(unset, uploads);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(UnsetInEveryUpload))]
    public async Task StatusesThatDoNotSay_BetweenSuspendedOnes_EndNoSuspension(Unset unset, Uploads uploads)
    {
        var before = Said(-5, false);
        var suspend = Said(0, true);
        var unsetFirst = Unsaid(5, unset);
        var still = Said(10, true);
        var unsetAgain = Unsaid(15, unset);
        var resume = Said(20, false);

        await (uploads switch
        {
            Uploads.One => UploadAsync(21, before, suspend, unsetFirst, still, unsetAgain, resume),
            Uploads.Each => UploadEachAsync((-5, before), (0, suspend), (5, unsetFirst), (10, still), (15, unsetAgain), (20, resume)),
            Uploads.UnsetOnesLate => UploadEachAsync(
                (-5, before), (0, suspend), (10, still), (11, unsetFirst), (20, resume), (21, unsetAgain)),
            _ => UploadEachAsync((-5, before), (5, unsetFirst), (15, unsetAgain), (16, still), (17, suspend), (20, resume)),
        });

        // The store ends the earlier of two suspensions at the start of the later, so the suspended time is the same.
        if (uploads == Uploads.SuspendedOnesLate)
            (await SuspensionsAsync()).Should().Equal((At(0), At(10)), (At(10), At(20)));
        else
            (await SuspensionsAsync()).Should().Equal((At(0), At(20)));
    }

    [Theory]
    [InlineData(Unset.MissingValue)]
    [InlineData(Unset.MissingStatus)]
    [InlineData(Unset.EmptyPump)]
    public async Task AStatusThatDoesNotSay_WhileThePumpDelivers_OpensNothing(Unset unset)
    {
        await UploadEachAsync((0, Said(0, false)), (5, Unsaid(5, unset)), (10, Said(10, false)));

        (await SuspensionsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStatusThatDoesNotSay_23HoursAfter_LeavesTheSuspensionOpen(bool oneUpload)
    {
        DeviceStatus[] statuses = [Said(0, true), Unsaid(5), Unsaid(23 * Hour)];

        await UploadAsync(statuses, oneUpload);

        (await SuspensionsAsync()).Should().Equal((At(0), null));
        (await RebuiltAsync()).Should().Equal((At(0), null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStatusThatDoesNotSay_25HoursAfter_EndsTheSuspensionAtTheFirstStatusAfterTheLastSuspendedOne(bool oneUpload)
    {
        DeviceStatus[] statuses =
            [Said(0, true), Unsaid(5), Said(10, true), Unsaid(15), Unsaid(20), Unsaid(25 * Hour)];

        await UploadAsync(statuses, oneUpload);

        (await SuspensionsAsync()).Should().Equal((At(0), At(15)));
        (await RebuiltAsync()).Should().Equal((At(0), At(15)));
    }

    [Theory]
    [InlineData(26 * Hour)]
    [InlineData(10 * Hour)]
    public async Task ADeliveringStatusAfterTheSuspensionExpired_AddsNothing(int sent)
    {
        await UploadAsync([Said(0, true), Unsaid(5), Unsaid(25 * Hour)], oneUpload: false);

        await UploadAsync(26 * Hour, Said(sent, false));

        (await SuspensionsAsync()).Should().Equal((At(0), At(5)));
        (await RebuiltAsync()).Should().Equal((At(0), At(5)));
    }

    [Fact]
    public async Task ASuspendedStatusAfterTheSuspensionExpired_OpensANewOne()
    {
        await UploadAsync([Said(0, true), Unsaid(5), Unsaid(25 * Hour), Said(26 * Hour, true)], oneUpload: false);

        (await SuspensionsAsync()).Should().Equal((At(0), At(5)), (At(26 * Hour), null));
        (await RebuiltAsync()).Should().Equal((At(0), At(5)), (At(26 * Hour), null));
    }

    /// <summary>
    /// The last status that says suspended, or the first one that does not say, arrives after the status that
    /// expires the suspension.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task AStatusArrivingAfterTheOneThatExpiresTheSuspension_GivesTheSpanTheSameEnd(int late)
    {
        DeviceStatus[] statuses = [Said(-5, false), Said(0, true), Unsaid(5), Unsaid(25 * Hour)];
        var lateOne = statuses.Single(s => s.Mills == Mills(late));

        await UploadAsync([.. statuses.Where(s => s != lateOne)], oneUpload: false);
        await UploadAsync(25 * Hour + 10, lateOne);

        (await SuspensionsAsync()).Should().Equal((At(0), At(5)));
        (await RebuiltAsync()).Should().Equal((At(0), At(5)));
    }

    /// <summary>
    /// The statuses after the last that says suspended come once it expired, so they end the suspension a day after its
    /// start, or at that last one when it is later (<see cref="PumpModeSpanClock"/>).
    /// </summary>
    [Theory]
    [InlineData(new[] { 0 }, new[] { 48 * Hour }, 24 * Hour)]
    [InlineData(new[] { 0 }, new[] { 48 * Hour, 49 * Hour }, 24 * Hour)]
    [InlineData(new[] { 0, Hour, 2 * Hour }, new[] { 26 * Hour + 5 }, 24 * Hour)]
    [InlineData(new[] { 0, 10 * Hour, 20 * Hour }, new[] { 44 * Hour + 5 }, 24 * Hour)]
    [InlineData(new[] { 0, 15 * Hour, 30 * Hour }, new[] { 54 * Hour + 5 }, 30 * Hour)]
    public async Task AStatusThatDoesNotSay_FirstSentAfterTheSuspensionExpired_EndsItNoLaterThanItsLimit(
        int[] suspended, int[] unset, int end)
    {
        DeviceStatus[] statuses = [.. suspended.Select(m => Said(m, true)), .. unset.Select(m => Unsaid(m))];

        await UploadAsync(statuses, oneUpload: false);

        (await SuspensionsAsync()).Should().Equal((At(0), At(end)));
        (await RebuiltAsync()).Should().Equal((At(0), At(end)));
    }

    [Fact]
    public async Task APumpClockThatJumpsAheadDuringTheSuspension_DoesNotMoveTheLimitOfItsEnd()
    {
        var ahead = Said(2 * Hour, true);
        ahead.Pump!.Clock = At(52 * Hour).ToString("o");

        await UploadAsync([Said(0, true), ahead, Unsaid(48 * Hour)], oneUpload: false);

        (await SuspensionsAsync()).Should().Equal((At(0), At(24 * Hour)));
        (await RebuiltAsync()).Should().Equal((At(0), At(24 * Hour)));
    }

    [Fact]
    public async Task StatusesInOneUpload_FirstOneThatDoesNotSayAfterTheSuspensionExpired_EndItNoLaterThanItsLimit()
    {
        await UploadAsync([Said(0, true), Said(2 * Hour, true), Unsaid(48 * Hour)], oneUpload: true);

        (await SuspensionsAsync()).Should().Equal((At(0), At(24 * Hour)));
        (await RebuiltAsync()).Should().Equal((At(0), At(24 * Hour)));
    }

    [Fact]
    public async Task ALateStatusThatDoesNotSay_SentAfterTheLimit_LeavesTheEndOfTheExpiredSuspension()
    {
        await UploadAsync([Said(0, true), Unsaid(48 * Hour)], oneUpload: false);
        await UploadAsync(49 * Hour, Unsaid(30 * Hour));

        (await SuspensionsAsync()).Should().Equal((At(0), At(24 * Hour)));
        (await RebuiltAsync()).Should().Equal((At(0), At(24 * Hour)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStatusThatSays_AfterTheSuspensionEndedAtItsLimit_LeavesThatEnd(bool suspended)
    {
        await UploadAsync([Said(0, true), Unsaid(48 * Hour), Said(50 * Hour, suspended)], oneUpload: false);

        (DateTime, DateTime?)[] expected = suspended
            ? [(At(0), At(24 * Hour)), (At(50 * Hour), null)]
            : [(At(0), At(24 * Hour))];
        (await SuspensionsAsync()).Should().Equal(expected);
        (await RebuiltAsync()).Should().Equal(expected);
    }

    /// <summary>The pump said that it delivers inside a suspension an expiry ended, so that one is cut there.</summary>
    [Theory]
    [InlineData(10 * Hour)]
    [InlineData(48 * Hour)]
    public async Task ALateDeliveringStatus_InsideAnExpiredSuspension_CutsIt(int firstUnset)
    {
        await UploadAsync([Said(0, true), Unsaid(firstUnset), Unsaid(firstUnset + 15 * Hour)], oneUpload: false);

        await UploadAsync(firstUnset + 16 * Hour, Said(Hour, false));

        (await SuspensionsAsync()).Should().Equal((At(0), At(Hour)));
        (await RebuiltAsync()).Should().Equal((At(0), At(Hour)));
    }

    /// <summary>
    /// Uploads, each as the hour it arrives and its statuses: S says suspended, D delivering, and U does not say, at the
    /// hour after the letter, with the time its pump clock reads after an @. Then the suspensions they leave, live and after a rebuild.
    /// </summary>
    [Theory]
    [InlineData("0 S0 | 23 D23", "0-23")]
    [InlineData("0 S0 | 24 D24", "0-24")]
    [InlineData("0 S0 | 72 D72", "0-24")]
    [InlineData("72 S0 D72", "0-24")]
    [InlineData("0 S0 | 5 U5 | 30 D30", "0-5")]
    [InlineData("0 S0 | 15 S15 | 30 S30 | 31 D31", "0-30")]
    [InlineData("0 S0 | 15 S15 | 30 S30 | 60 D60", "0-30")]
    [InlineData("0 S0 | 20 S20 | 40 S40 | 41 D41", "0-40")]
    [InlineData("0 S0 | 40 S40", "0-24 40-open")]
    [InlineData("0 S0 | 40 S40 | 41 D41", "0-24 40-41")]
    [InlineData("41 S0 S40 D41", "0-24 40-41")]
    [InlineData("0 S0 | 5 S5 | 40 S40 | 41 S40", "0-24 40-open")]
    [InlineData("0 S0 | 10 U10 | 40 S40", "0-10 40-open")]
    [InlineData("0 S0 | 5 S5 | 72 D72 | 73 D72", "0-24")]
    [InlineData("0 S0 | 72 D72 | 73 S30", "0-24 30-54")]
    public async Task ASuspensionNoStatusConfirmedForADay_EndsAtItsLimit_WhateverTheNextStatusSays(string uploads, string expected) =>
        await LeavesAsync(uploads, expected);

    [Theory]
    [InlineData("0 S0 | 72 D72 | 73 D10", "0-10")]
    [InlineData("0 S0 | 72 D72 | 73 U10", "0-10")]
    [InlineData("0 S0 | 72 D72 | 73 D1 | 74 S5", "0-1 5-29")]
    [InlineData("0 S0 | 3 S3 | 5 U5 | 28 U28 | 29 D10", "0-5")]
    public async Task AStatusDatedInTheSilence_ArrivingAfterTheSuspensionExpired_MovesItsEnd(string uploads, string expected) =>
        await LeavesAsync(uploads, expected);

    /// <summary>The next status that says suspended opens again until the end the suspension had, as in any other cut.</summary>
    [Fact]
    public async Task ALateDeliveringStatus_BeforeOtherSuspendedOnes_CutsTheExpiredSuspension() =>
        await LeavesAsync("0 S0 | 5 S5 | 10 S10 | 15 S15 | 20 S20 | 44:05 U44:05 | 45 D1", "0-1 5-24");

    private const string ExpiredAtTen = "0 S0 | 10 U10 | 25 U25";

    private const string DeliveredAfterTen = "0 S0 | 10 U10 | 26 D26";
    private const string SuspendedAtForty = "0 S0 | 10 U10 | 40 S40";

    public static TheoryData<string, string> LateSuspendedStatuses() => new()
    {
        { $"{ExpiredAtTen} | 26:30 {Said('S', 1, 26)}", "0-10 11-open" },
        { $"{ExpiredAtTen} | {Each(Said('S', 1, 26))}", "0-10 11-open" },
        { $"{ExpiredAtTen} | {Each(NewestFirst(Said('S', 1, 26)))}", $"0-10 {string.Join(' ', Enumerable.Range(11, 15).Select(h => $"{h}-{h + 1}"))} 26-open" },
        { $"{ExpiredAtTen} | 26:30 S5", "0-10" },
        { $"{ExpiredAtTen} | 26:30 S5 | 26:31 S26", "0-10 26-open" },
        { $"{ExpiredAtTen} | 26:30 S12", "0-10 12-open" },
        { $"{ExpiredAtTen} | 40 U40 | 41 S5", "0-10" },
        { $"{DeliveredAfterTen} | 26:30 S5", "0-10" },
        { $"{DeliveredAfterTen} | 26:30 S5 | 26:40 D26", "0-10" },
        { $"{DeliveredAfterTen} | 26:30 S5 D26", "0-10" },
        { "0 S0 | 26 D26 | 26:30 S5 | 26:40 D26", "0-24" },
        { "0 S0 | 3 U3 | 26 D26 | 26:30 S2 | 30 U7 D30", "0-3" },
        { "0 S0 | 15 S15 | 30 S30 | 60 D60 | 60:10 S30", "0-30" },
        { $"{SuspendedAtForty} | 41 {Said('S', 11, 39)}", "0-10 11-40 40-open" },
        { $"{SuspendedAtForty} | {Each(Said('S', 11, 39), 41)}", "0-10 11-24 25-40 40-open" },
    };

    [Theory]
    [MemberData(nameof(LateSuspendedStatuses))]
    public async Task SuspendedStatuses_ArrivingAfterTheSuspensionExpired_LeaveItsEnd_AndOpenAnotherPastIt(string uploads, string expected) =>
        await LeavesAsync(uploads, expected);

    public static TheoryData<string, string> DeliveringStatusesAfterLateSuspendedOnes() => new()
    {
        { $"{ExpiredAtTen} | 26:30 S5 D26", "0-10" },
        { $"{ExpiredAtTen} | 26:30 {Said('S', 1, 26)} | 27 D27", "0-10 11-26" },
        { $"{ExpiredAtTen} | {Each(Said('S', 1, 26))} | 27 D27", "0-10 11-26" },
        { $"{ExpiredAtTen} | {Each(Said('S', 1, 26))} | 27 D7:30", "0-7.5 8-10 11-open" },
        { $"{ExpiredAtTen} | 26:30 {Said('S', 1, 26)} | 27 D7:30", "0-7.5 8-10 11-open" },
        { $"{ExpiredAtTen} | 26:30 {Said('S', 1, 26)} | 27 D27 | 28 D7:30", "0-7.5 8-10 11-26" },
        { $"{ExpiredAtTen} | 26:30 {Said('S', 1, 6)} D7 {Said('S', 8, 26)}", "0-7 8-10 11-open" },
        { $"{ExpiredAtTen} | {Each($"{Said('S', 1, 6)} D7 {Said('S', 8, 26)}")}", "0-7 8-open" },
        { $"{ExpiredAtTen} | {Each(Said('D', 7, 26))}", "0-7" },
        { $"{ExpiredAtTen} | {Each($"S23 {NewestFirst(Said('D', 12, 22))}")}", "0-10 23-open" },
        { "0 S0 | 10 U10 | 30 D30 | 31 S20", "0-10 20-24" },
    };

    [Theory]
    [MemberData(nameof(DeliveringStatusesAfterLateSuspendedOnes))]
    public async Task ADeliveringStatus_AfterLateSuspendedOnes_EndsWhatTheyReport(string uploads, string expected) =>
        await LeavesAsync(uploads, expected);

    /// <summary>
    /// The pump clock of the first status after the last suspended one gives the end, and it is behind, so the end is
    /// before suspended statuses that it counts. Sent again, none of them opens a suspension.
    /// </summary>
    [Theory]
    [InlineData("0 S0 | 5 S5 | 5:05 U5:05@4:50 | 29:10 D29:10", "0-4.83")]
    [InlineData("0 S0 | 5 S5 | 5:05 U5:05@4:50 | 29:10 U29:10", "0-4.83")]
    [InlineData("0 S0 | 5 S5 | 5:02 S5:02 | 5:04 S5:04 | 5:05 U5:05@4:50 | 29:10 D29:10", "0-4.83")]
    [InlineData("0 S0 | 5 S5 | 5:02 S5:02 | 5:04 S5:04 | 5:05 U5:05@4:50 | 29:10 U29:10", "0-4.83")]
    [InlineData("29:10 S0 S5 S5:02 U5:05@4:50 D29:10", "0-4.83")]
    [InlineData("0 S0 | 5 S5 | 5:05 U5:05@4:50 | 5:07 U5:07@4:45 | 29:10 D29:10", "0-4.83")]
    [InlineData("0 S0 | 5 S5 | 5:07 U5:07@4:45 | 29:10 U29:10 | 29:20 U5:05@4:50", "0-4.75")]
    [InlineData("0 S0 | 5 S5 | 5:05 U5:05@6 | 29:10 D29:10", "0-5.08")]
    [InlineData("0 S0 | 5 S5 | 5:05 U5:05@4:50 | 29:10 D29:10 | 29:15 S12", "0-4.83 12-24")]
    [InlineData("0 S0 | 10 U10@9:50 | 30 D30 | 30:10 S9:55", "0-9.83")]
    [InlineData("0 S0 | 10 U10@9:50 | 12 U12@9:50 | 30 D30 | 30:10 S11", "0-9.83")]
    [InlineData("0 S0 | 10 U10@9:50 | 25 U25 | 26 D26 | 31 U31@9:50 | 40 D40 | 41 S30", "0-9.83 30-40")]
    public async Task AnEndByAPumpClockThatIsWrong_CountsTheSuspendedStatusesBeforeIt(string uploads, string expected) =>
        await LeavesAsync(uploads, expected);

    /// <summary>How the pump clock of the app that does not say reads against the time it sends a status.</summary>
    public enum PumpClock
    {
        Right,
        Behind,
        Ahead,
        Frozen,
    }

    private static readonly string[] LateStatuses =
        ["S9:55", "S9:55 S10:05", "S10:05 S20", "S9:55 D15", "S9:55 S10:05 D15 S20", "D13 D21 S23"];

    private static readonly string[] LiveStatuses = ["", " | 31 S31", " | 31 D31"];

    public static TheoryData<PumpClock, char> ClocksAndExpirers()
    {
        var data = new TheoryData<PumpClock, char>();
        foreach (var clock in Enum.GetValues<PumpClock>())
        {
            data.Add(clock, 'U');
            data.Add(clock, 'D');
        }

        return data;
    }

    /// <summary>
    /// A suspension that expired at hour 10, once <paramref name="expirer"/> says so at hour 30, then late statuses around
    /// that end, and then a live status or none. A failure names each history that breaks a rule, in the form
    /// <see cref="LeavesAsync"/> takes.
    /// </summary>
    [Theory]
    [MemberData(nameof(ClocksAndExpirers))]
    public async Task LateStatusesAroundAnExpiredEnd_KeepTheRules_InEachOrderOfArrival(PumpClock clock, char expirer)
    {
        var broken = new List<string>();
        string[] bases = [$"S0 U10 {expirer}30", $"S0 S5 U10 U12 {expirer}30"];
        for (var i = 0; i < LateStatuses.Length; i++)
        {
            for (var b = 0; b < bases.Length; b++)
            {
                var stored = string.Join(" | ", bases[b].Split(' ').Select(s => $"{Time(SentAt(s))} {Clocked(s, clock)}"));
                var live = LiveStatuses[(i + b + (expirer == 'D' ? 2 : 0)) % LiveStatuses.Length];
                foreach (var late in new[]
                {
                    $"30:10 {LateStatuses[i]}", Each(LateStatuses[i], 30), Each(NewestFirst(LateStatuses[i]), 30),
                }.Distinct())
                {
                    await CheckRulesAsync($"{stored} | {late}{live}", broken);
                }
            }
        }

        broken.Should().BeEmpty();
    }

    private static string Clocked(string status, PumpClock clock) => status[0] != 'U' ? status : clock switch
    {
        PumpClock.Behind => $"{status}@{Time(SentAt(status) - 10)}",
        PumpClock.Ahead => $"{status}@{Time(SentAt(status) + 30)}",
        PumpClock.Frozen => $"{status}@9:50",
        _ => status,
    };

    /// <summary>
    /// Folds <paramref name="uploads"/> in an empty store, and adds each rule they break to <paramref name="broken"/>:
    /// suspended statuses take no withheld time away, and add none when the end counts them all, a status sent again
    /// changes no span, and a rebuild gives the same spans.
    /// </summary>
    private async Task CheckRulesAsync(string uploads, List<string> broken)
    {
        await _context.StateSpans.ExecuteUpdateAsync(set => set.SetProperty(s => s.SupersededById, (Guid?)null));
        await _context.StateSpans.ExecuteDeleteAsync();
        await _context.PumpSnapshots.ExecuteDeleteAsync();
        _context.ChangeTracker.Clear();

        var arrived = new List<string>();
        List<(DateTime Start, DateTime? End)> spans = [];
        foreach (var upload in uploads.Split(" | "))
        {
            var statuses = upload.Split(' ')[1..];
            var before = Withheld(spans);
            await FoldAsync(upload);
            spans = await SuspensionsAsync();
            if (statuses.All(s => s[0] == 'S'))
            {
                if (Withheld(spans) < before)
                    broken.Add($"{uploads}: {upload} lowers the withheld time from {before} to {Withheld(spans)}");
                if (arrived.Count > 1 && statuses.All(s => CountedByTheEnd(s, arrived)) && Withheld(spans) > before)
                    broken.Add($"{uploads}: {upload} raises the withheld time from {before} to {Withheld(spans)}");
            }

            arrived.AddRange(statuses);
        }

        var live = Text(spans);
        var minute = Minute(uploads.Split(" | ")[^1].Split(' ')[0]);
        foreach (var status in arrived)
        {
            minute++;
            await FoldAsync($"{Time(minute)} {status}");
            if (Text(await SuspensionsAsync()) is var again && again != live)
            {
                broken.Add($"{uploads}: {status} sent again gives {again}, not {live}");
                break;
            }
        }

        if (Text(await RebuiltAsync()) is var rebuilt && rebuilt != live)
            broken.Add($"{uploads}: rebuilt gives {rebuilt}, not {live}");
    }

    /// <summary>
    /// Whether the end at hour 10 counts <paramref name="suspended"/>: it is dated before that end, or a frozen pump clock
    /// gave the end in a status sent after it, and none that arrived says the pump delivered before that one.
    /// </summary>
    private static bool CountedByTheEnd(string suspended, List<string> arrived) =>
        SentAt(suspended) < 10 * Hour
        || arrived.Any(s => s[0] == 'U' && ClockOf(s) == 9 * Hour + 50 && SentAt(s) > SentAt(suspended) && SentAt(s) > 10 * Hour
            && !arrived.Any(d => d[0] == 'D' && SentAt(d) < SentAt(s)));

    /// <summary>The suspended time to hour 48, where an open suspension is read to.</summary>
    private static TimeSpan Withheld(List<(DateTime Start, DateTime? End)> spans) =>
        Joined(spans).Aggregate(TimeSpan.Zero, (sum, s) => sum + ((s.End ?? At(48 * Hour)) - s.Start));

    /// <summary><paramref name="spans"/>, in the order they start, with those that touch or overlap as one.</summary>
    private static List<(DateTime Start, DateTime? End)> Joined(List<(DateTime Start, DateTime? End)> spans)
    {
        var joined = new List<(DateTime Start, DateTime? End)>();
        foreach (var span in spans.Where(s => s.End != s.Start).OrderBy(s => s.Start))
        {
            if (joined.Count == 0 || joined[^1].End < span.Start)
                joined.Add(span);
            else if (joined[^1].End is { } end && !(span.End <= end))
                joined[^1] = (joined[^1].Start, span.End);
        }

        return joined;
    }

    private static string Time(int minute) => $"{minute / Hour}:{minute % Hour:00}";

    /// <summary>Every order of arrival of each history, all of it after the suspension at 0 could expire.</summary>
    public static TheoryData<string> LateOrders()
    {
        var data = new TheoryData<string>();
        foreach (var history in new[] { "S0 S5 U10 U40", "S0 U10 S40 D45", "S0 S5 D20 S40", "S0 D7 S8 U40", "S0 S20 S30 D40" })
        {
            foreach (var order in Permutations(history.Split(' ')))
                data.Add(string.Join(" | ", order.Select((status, i) => $"46:0{i} {status}")));
        }

        return data;
    }

    /// <summary>
    /// Every order of arrival of each history, each status when it is sent or a minute after the one that arrives before
    /// it, so some arrive before the suspension expired and some after.
    /// </summary>
    public static TheoryData<string> OrdersAroundAnExpiry()
    {
        var data = new TheoryData<string>();
        foreach (var history in new[]
        {
            "S0 U10 U25 S5", "S0 U10 S12 U25", "S0 S20 U22 D47", "S0 U10 S40 D45", "S0 S5 D20 S40", "S0 S3 U5 S26",
            "S0 U10 D26 S5", "S0 U10 U25 D7", "S0 S5 U5:05@4:50 D29:10",
        })
        {
            foreach (var order in Permutations(history.Split(' ')))
            {
                var arrives = -1;
                data.Add(string.Join(" | ", order.Select(status =>
                {
                    arrives = Math.Max(arrives + 1, SentAt(status));
                    return $"{arrives / Hour}:{arrives % Hour:00} {status}";
                })));
            }
        }

        return data;
    }

    /// <summary>The rebuild leaves out the uploads that change nothing, so it must find every one that did.</summary>
    [Theory]
    [MemberData(nameof(LateOrders))]
    [MemberData(nameof(OrdersAroundAnExpiry))]
    public async Task ARebuild_GivesTheSpansTheUploadsGave_InEveryOrderOfArrival(string uploads)
    {
        await FoldAsync(uploads);
        var live = Text(await SuspensionsAsync());

        Text(await RebuiltAsync()).Should().Be(live);
    }

    [Theory]
    [MemberData(nameof(LateOrders))]
    [MemberData(nameof(OrdersAroundAnExpiry))]
    public async Task AStatusSentAgain_ChangesNoSpan_InEveryOrderOfArrival(string uploads)
    {
        await FoldAsync(uploads);

        await SendAgainAsync(uploads);
    }

    /// <summary>
    /// A delivering status within a quarter of an hour of the last suspended one says when the pump resumed. After a
    /// longer gap it ends the suspension no later than an expiry would, and the end is marked as one.
    /// </summary>
    [Theory]
    [InlineData("0 S0 | 0:15 D0:15", "0-0.25", false)]
    [InlineData("0 S0 | 0:16 D0:16", "0-0.27", true)]
    [InlineData("0 S0 | 6 D6", "0-6", true)]
    [InlineData("0 S0 | 5:55 S5:55 | 6 D6", "0-6", false)]
    [InlineData("0 S0 | 20 S20 | 44 D44", "0-24", true)]
    [InlineData("0 S0 | 20 S20 | 30 S30 | 44 D44", "0-30", true)]
    [InlineData("0 S0 | 20 S20 | 40 S40 | 40:10 D40:10", "0-40.17", false)]
    // The suspended status that shows when the pump was still suspended arrives after the delivering one.
    [InlineData("0 S0 | 6 D6 | 6:05 S5:55", "0-6", false)]
    [InlineData("0 S0 | 6 D6 | 6:05 S3", "0-6", true)]
    // What a late delivering status leaves of the suspension keeps its limit when the later statuses are sent again.
    [InlineData("0 S0 | 5 S5 | 28 S28 | 50 D50 | 50:05 D4", "0-4 5-28", true)]
    [InlineData("0 S0 | 5 S5 | 28 S28 | 59 D59 | 59:05 D0:10", "0-0.17 5-28", false)]
    // Neither opens a second suspension past the end of the expired one.
    [InlineData("0 S0 | 1 U1 | 24:05 U24:05 | 24:10 D23:30", "0-1", true)]
    [InlineData("0 S0 | 10 U10 | 25 U25 | 25:10 S5 | 26 D26", "0-10", true)]
    [InlineData("0 S0 | 10 U10 | 25 U25 | 25:10 S5 D26", "0-10", true)]
    public async Task ADeliveringStatusAfterAGap_MovesNoEndPastTheOneReadersUsed(string uploads, string expected, bool marked)
    {
        await LeavesAsync(uploads, expected);

        (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false))
            .First(s => s.EndTimestamp != s.StartTimestamp).EndedByExpiry().Should().Be(marked);
    }

    /// <summary>Only an end that no status gave is marked: readers of insulin delivery treat it as an open one.</summary>
    [Theory]
    [InlineData("0 S0 | 72 D72", true)]
    [InlineData("0 S0 | 72 U72", true)]
    [InlineData("0 S0 | 40 S40", true)]
    [InlineData("0 S0 | 23 D23", true)]
    [InlineData("0 S0 | 72 D72 | 73 D10", true)]
    [InlineData("0 S0 | 72 D72 | 73 U10", true)]
    public async Task TheEndOfAnExpiredSuspension_IsMarked(string uploads, bool marked)
    {
        await FoldAsync(uploads);

        (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false))
            .First().EndedByExpiry().Should().Be(marked);
    }

    /// <summary>The late suspended status that the cut opens is hours older than the delivering one stored after it.</summary>
    [Theory]
    [InlineData("0 S0 | 27 D27 | 28 S24 | 29 D1", "0-1 24-27")]
    [InlineData("0 S0 | 10 U10@9:50 | 26 D26 | 27 S9:55 | 28 D3", "0-3 9.92-26")]
    public async Task ASuspendedStatusThatACutOpens_EndsAtAMarkedEndAfterAGap(string uploads, string expected)
    {
        await LeavesAsync(uploads, expected);

        (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false))
            .Last(s => s.EndTimestamp != s.StartTimestamp).EndedByExpiry().Should().BeTrue();
    }

    [Fact]
    public async Task WhatALateDeliveringStatusLeavesOfAnExpiredSuspension_IsMarkedWhereItKeepsTheEnd()
    {
        await FoldAsync("0 S0 | 5 S5 | 10 S10 | 15 S15 | 20 S20 | 44:05 U44:05 | 45 D0:10");

        (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false))
            .Select(s => (s.StartTimestamp, s.EndedByExpiry())).Should().Equal((At(0), false), (At(5 * Hour), true));
    }

    /// <summary>
    /// A treatment suspended the pump after the status's suspension expired, and none resumed it: the status that ends the
    /// silence ends that one at its own time.
    /// </summary>
    [Fact]
    public async Task ADeliveringStatusThatEndsASilence_EndsTheSuspensionATreatmentOpenedInIt()
    {
        await FoldAsync("0 S0 | 10 U10");
        _clock.AdjustTime(new DateTimeOffset(At(35 * Hour)));
        await _spans.UpsertStateSpanAsync(
            new StateSpan
            {
                Category = StateSpanCategory.PumpMode,
                State = nameof(PumpModeState.Suspended),
                StartTimestamp = At(35 * Hour),
                Source = "openaps",
                OriginalId = "suspend-treatment",
            },
            WriteOrigin.Live);

        await FoldAsync("40 D40");

        Text(await SuspensionsAsync()).Should().Be("0-10 35-40");
    }

    /// <summary>The time each day from the suspension's start that the readers of the daily dose count as suspended.</summary>
    [Theory]
    [InlineData(0, 24)]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    public async Task AGapOfThreeDays_WithholdsTheBasalOfTheFirstDayOnly(int day, double hours)
    {
        await FoldAsync("0 S0 | 72 D72");
        var spans = await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode);

        StatisticsService.DeliveredWithin(
                [], PumpSuspensions.Of(spans), At(day * 24 * Hour), Mills((day + 1) * 24 * Hour))
            .Sum(p => (p.EndMills!.Value - p.StartMills) / 3_600_000.0).Should().Be(hours);
    }

    /// <summary>A person set the end, so no status that arrives later moves it.</summary>
    [Fact]
    public async Task AnEndAPersonSetOnAnExpiredSuspension_Stays()
    {
        await FoldAsync("0 S0 | 72 D72");
        var span = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Single();
        span.EndTimestamp = At(12 * Hour);
        await _spans.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live);

        await FoldAsync("73 D5");

        Text(await SuspensionsAsync()).Should().Be("0-12");
    }

    /// <summary>
    /// Two apps, one of which does not say, whose statuses arrive a little out of order while the pump is suspended and
    /// after it: one read of the spans around each upload. Only the late suspended status, with one stored after it, asks
    /// whether a day passed since.
    /// </summary>
    [Fact]
    public async Task StatusesOfASuspensionThatDoesNotExpire_CostNoReadOfItsSpanForAnExpiry()
    {
        await UploadEachAsync(
            (0, Said(0, false)), (5, Said(5, true)), (11, Unsaid(11)), (12, Said(10, true)), (15, Said(15, true)),
            (20, Said(20, false)), (25, Said(25, false)), (26, Unsaid(26)));

        (await SuspensionsAsync()).Should().Equal((At(5), At(20)));
        _pumpCalls.Should().ContainSingle(c => c.Name == nameof(IPumpSnapshotRepository.GetFirstOfSilenceAsync));
        _spanCalls.Count(c => c.Name == nameof(IStateSpanService.GetStateSpansAroundPastClampAsync)
            && Equals(c.Args![0], StateSpanCategory.PumpMode)).Should().Be(8, "one for each upload");
    }

    /// <summary>
    /// A suspended status that arrives late, or a pump clock that is wrong, leaves the time that the same statuses give in
    /// the order they were sent.
    /// </summary>
    [Theory]
    // The pump clock of the status that ends it is ahead, and that status arrived first.
    [InlineData("0 D0 | 42:10 D42:10@42:25 | 43 S24:10", "24.17-42.17")]
    [InlineData("0 D0 | 42:10 U42:10@42:25 | 60 D60 | 61 S24:10", "24.17-42.17")]
    // The pump clock of the delivering status is behind, so the suspended one sent before it is dated after the end.
    [InlineData("0 S0 | 10 D10@9:50 | 10:05 S9:55 | 11 D3", "0-3 9.92-10")]
    [InlineData("0 S0 | 10 D10@9:50 | 10:05 S9:55 | 11 D3 | 20 D20", "0-3 9.92-10")]
    // An hour behind in every status.
    [InlineData("30:10 S30:10@29:10 | 60 U60@59 | 60:05 D60:05@59:05 | 61 U54@53", "29.17-53")]
    // Frozen when the first suspension ended.
    [InlineData("3 S3 | 18 S18 | 21 U21@7:44 | 51:10 S51:10 | 74 D69 | 75 D15:05", "3-7.73 18-21 51.17-69")]
    // Exactly a day after the start of the one before.
    [InlineData("0 S0 | 1 S0:55@0 | 45 D45@44 | 46 S0:05@0 S0:30@0 D0:35@0 S25@24", "0-24 0-24 24-44")]
    public async Task ALateOrWronglyClockedStatus_SuspendsNoTimeThatTheStatusesInOrderDoNot(string uploads, string expected) =>
        await LeavesAsync(uploads, expected);

    public static TheoryData<string> LateRuns()
    {
        var data = new TheoryData<string>();
        foreach (var history in new[] { "S0 S20 S25 D50", "S0 S20 S25 D40", "S0 S20 S25 U50", "S0 S12 S30 D60" })
        {
            foreach (var order in Permutations(history.Split(' ')))
            {
                var arrives = -1;
                data.Add(string.Join(" | ", order.Select(status =>
                {
                    arrives = Math.Max(arrives + 1, SentAt(status));
                    return $"{Time(arrives)} {status}";
                })));
            }
        }

        return data;
    }

    /// <summary>
    /// The suspended statuses are one run with no day between two of them, so in every order of arrival they suspend no time
    /// past the end they have in order, but for the quarter of an hour that a late one counts for.
    /// </summary>
    [Theory]
    [MemberData(nameof(LateRuns))]
    public async Task ARunOfSuspendedStatuses_InEveryOrderOfArrival_RunsNoLongerThanInOrder(string uploads)
    {
        await FoldAsync(uploads);

        var last = uploads.Split(' ').Where(s => s[0] == 'S').Max(SentAt);
        var spans = await SuspensionsAsync();
        spans.Should().OnlyContain(s => s.End != null && s.End <= At(last).Add(PumpSuspensions.Confirmed));
        Joined(spans)[0].Should().Match<(DateTime Start, DateTime? End)>(s => s.Start == T && s.End >= At(24 * Hour));
        await SendAgainAsync(uploads);
        var live = Text(await SuspensionsAsync());
        Text(await RebuiltAsync()).Should().Be(live);
    }

    /// <summary>
    /// AAPS says suspended by the text of its running mode. Its late status at 20 joins the one at 25 to the run from 0, as one
    /// with the flag does.
    /// </summary>
    [Fact]
    public async Task ALateStatusWhoseTextSaysSuspended_JoinsTheRun()
    {
        static DeviceStatus Texted(int hour) => Sent(hour * Hour, "openaps://aaps",
            new PumpStatus { Status = new PumpStatusDetails { Status = Nocturne.Core.Models.V4.PumpSnapshotSuspension.SuspendedTexts[0] } });
        await UploadAsync(0, Texted(0));
        await FoldAsync("40 D40");
        await UploadAsync(41 * Hour, Texted(25));

        await UploadAsync(42 * Hour, Texted(20));

        Text(await SuspensionsAsync()).Should().Be("0-24 25-25.25");
    }

    /// <summary>
    /// The suspension at 9:55 was stored open, though the status at 10 that says when the pump resumed is stored. The next
    /// one that repeats it ends the suspension there, not at its own time.
    /// </summary>
    [Fact]
    public async Task ARepeatedDeliveringStatus_EndsAStoredOpenSuspensionWhereTheFirstOneSaysThePumpResumed()
    {
        await FoldAsync("0 S0 | 10 D10@9:50 | 10:05 S9:55 | 11 D3");
        await _context.StateSpans.Where(s => s.StartTimestamp == At(9 * Hour + 55))
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.EndTimestamp, (DateTime?)null).SetProperty(s => s.MetadataJson, (string?)null));
        _context.ChangeTracker.Clear();

        await FoldAsync("20 D20");

        Text(await SuspensionsAsync()).Should().Be("0-3 9.92-10");
    }

    /// <summary>
    /// A late suspended status continues the suspension that expired, unless a day passed between two of its statuses. What
    /// it opens past the end of that one runs no longer than a day after the first of them, or to the last of them, and for a
    /// quarter of an hour when both have passed.
    /// </summary>
    [Theory]
    [InlineData("0 S0 | 20 S20 | 50 D50 | 51 S25", "0-24 25-25.25")]
    [InlineData("0 S0 | 20 S20 | 45 U45 | 46 S25 | 47 D47", "0-24 25-25.25")]
    [InlineData("0 S0 | 10 U10 | 25 U25 | 25:10 S12 | 40 D40", "0-10 12-24")]
    [InlineData("0 S0 | 72 D72 | 73 S20 S40 S60", "0-24 40-60")]
    [InlineData("0 S0 | 10 U10 | 34:30 D34:30 | 50 S5 | 51 S26 | 52 S12", "0-10 12-26 26-26.25")]
    [InlineData("0 S0 | 20 S20 | 72 D72 | 73 S24:05 | 73:01 S24:10 | 73:02 S24:20 | 73:03 S24:25", "0-24 24.08-24.33 24.42-24.67")]
    [InlineData("0 S0 | 72 D72 | 73 S20 | 74 S40 | 75 S60", "0-24 40-40.25 60-60.25")]
    public async Task ASuspendedStatusArrivingAfterTheSuspensionExpired_RunsNoLongerThanThatOneWould(string uploads, string expected) =>
        await LeavesAsync(uploads, expected);

    private async Task LeavesAsync(string uploads, string expected)
    {
        await FoldAsync(uploads);

        Text(await SuspensionsAsync()).Should().Be(expected);
        await SendAgainAsync(uploads);
        Text(await RebuiltAsync()).Should().Be(expected);
    }

    /// <summary>
    /// Uploads each status of <paramref name="uploads"/> again, unchanged, as an app does that did not see the answer to
    /// the first upload. None changes a span.
    /// </summary>
    private async Task SendAgainAsync(string uploads)
    {
        var before = Text(await SuspensionsAsync());
        var all = uploads.Split(" | ").Select(upload => upload.Split(' ')).ToList();
        var minute = Minute(all[^1][0]);
        foreach (var status in all.SelectMany(upload => upload[1..]).Distinct())
        {
            minute++;
            await FoldAsync($"{minute / Hour}:{minute % Hour:00} {status}");
            Text(await SuspensionsAsync()).Should().Be(before, "{0}, sent again, says nothing new", status);
        }
    }

    private async Task FoldAsync(string uploads)
    {
        foreach (var upload in uploads.Split(" | "))
        {
            var parts = upload.Split(' ');
            await UploadAsync(Minute(parts[0]), [.. parts[1..].Select(Status)]);
        }

        static DeviceStatus Status(string status) => status[0] switch
        {
            'S' => WithClock(Said(SentAt(status), true), ClockOf(status)),
            'D' => WithClock(Said(SentAt(status), false), ClockOf(status)),
            _ => WithClock(Unsaid(SentAt(status)), ClockOf(status)),
        };

        static DeviceStatus WithClock(DeviceStatus status, int? clock)
        {
            if (clock is { } minute)
                status.Pump!.Clock = At(minute).ToString("o");
            return status;
        }
    }

    /// <summary>The minute <paramref name="status"/> was sent: "U5:05", or "U5:05@4:50" with a pump clock that reads 4:50.</summary>
    internal static int SentAt(string status) => Minute(status[1..].Split('@')[0]);

    /// <summary>The minute the pump clock of <paramref name="status"/> reads, when it has one.</summary>
    internal static int? ClockOf(string status) => status.Split('@') is [_, var clock] ? Minute(clock) : null;

    /// <summary>The minute of <paramref name="time"/>, an hour or an hour and minutes.</summary>
    internal static int Minute(string time) =>
        time.Split(':') is [var hour, var minute] ? int.Parse(hour) * Hour + int.Parse(minute) : int.Parse(time) * Hour;

    /// <summary>A status an hour that says the same, from one hour through another.</summary>
    private static string Said(char what, int from, int through) =>
        string.Join(' ', Enumerable.Range(from, through - from + 1).Select(h => $"{what}{h}"));

    /// <summary>An upload for each of <paramref name="statuses"/>, a minute apart from a minute past <paramref name="hour"/> on.</summary>
    private static string Each(string statuses, int hour = 26) =>
        string.Join(" | ", statuses.Split(' ').Select((status, i) => $"{hour}:{i + 1:00} {status}"));

    private static string NewestFirst(string statuses) => string.Join(' ', statuses.Split(' ').AsEnumerable().Reverse());

    private static IEnumerable<string[]> Permutations(string[] items) =>
        items.Length <= 1
            ? [items]
            : items.SelectMany((item, i) => Permutations([.. items[..i], .. items[(i + 1)..]]).Select(rest => (string[])[item, .. rest]));

    /// <summary>The suspensions in hours, without those that end where they start.</summary>
    private static string Text(IEnumerable<(DateTime Start, DateTime? End)> suspensions) =>
        string.Join(' ', suspensions.Where(s => s.End != s.Start)
            .Select(s => $"{(s.Start - T).TotalHours:0.##}-{(s.End is { } end ? $"{(end - T).TotalHours:0.##}" : "open")}"));

    [Fact]
    public async Task AStatusWithNoPump_DoesNotExpireTheSuspension()
    {
        var noPump = Unsaid(25 * Hour);
        noPump.Pump = null;
        await UploadEachAsync((0, Said(0, true)), (25 * Hour, noPump));

        (await SuspensionsAsync()).Should().Equal((At(0), null));
    }

    /// <summary>The source dated the status a day ahead: no day has passed since the pump said suspended.</summary>
    [Fact]
    public async Task AStatusDatedADayAhead_DoesNotExpireTheSuspension()
    {
        await UploadEachAsync((0, Said(0, true)), (5, Unsaid(25 * Hour)));

        (await SuspensionsAsync()).Should().Equal((At(0), null));
    }

    /// <summary>An app that never says would have each upload read back to the start of its history.</summary>
    [Fact]
    public async Task StatusesOfAnAppThatNeverSays_ReadNothingPastTheStatusesBesideThem()
    {
        await UploadAsync([Unsaid(0), Unsaid(5), Unsaid(10)], oneUpload: false);

        _pumpCalls.Select(c => c.Name).Should().NotContain(name =>
            name == nameof(IPumpSnapshotRepository.GetNearestReportingAsync)
            || name == nameof(IPumpSnapshotRepository.GetFirstOfSilenceAsync));
    }

    /// <summary>A status arrives every few minutes while the pump is suspended, and none looks for an expired suspension.</summary>
    [Fact]
    public async Task SuspendedStatusesDuringASuspension_ReadNoReportsAroundAnEnd()
    {
        await UploadAsync([Said(0, true), Unsaid(5), Said(10, true), Unsaid(15), Said(20, true)], oneUpload: false);

        _pumpCalls.Select(c => c.Name).Should().NotContain(nameof(IPumpSnapshotRepository.GetReportsAsync));
    }

    /// <summary>Loop sends the value as <c>pump.suspended</c>, and leaves it out when it does not know.</summary>
    [Fact]
    public async Task TheSuspendedValueLoopSends_OpensAndEndsASuspension()
    {
        await UploadEachAsync(
            (0, Loop(0, "false")), (5, Loop(5, "true")), (10, Loop(10, null)), (15, Loop(15, "true")), (20, Loop(20, "false")));

        (await SuspensionsAsync()).Should().Equal((At(5), At(20)));
    }

    private static DateTime At(int minute) => T.AddMinutes(minute);

    private static long Mills(int minute) => new DateTimeOffset(At(minute)).ToUnixTimeMilliseconds();

    private static DeviceStatus Said(int sent, bool suspended) =>
        Sent(sent, "openaps://trio", new PumpStatus { Status = new PumpStatusDetails { Suspended = suspended } });

    private static DeviceStatus Unsaid(int sent, Unset unset = Unset.MissingStatus) => Sent(sent, "openaps://aaps", unset switch
    {
        Unset.MissingValue => new PumpStatus { Status = new PumpStatusDetails { Status = "normal" } },
        Unset.MissingStatus => new PumpStatus { Reservoir = 50 },
        _ => new PumpStatus(),
    });

    private static DeviceStatus Loop(int sent, string? suspended) => Sent(
        sent, "loop://iPhone",
        JsonSerializer.Deserialize<PumpStatus>(
            $$"""{ "manufacturer": "Insulet"{{(suspended is null ? "" : $", \"suspended\": {suspended}")}} }""")!);

    private static DeviceStatus Sent(int sent, string device, PumpStatus pump) => new()
    {
        Id = $"{device}-{sent}",
        Mills = Mills(sent),
        Device = device,
        Pump = pump,
    };

    private async Task UploadAsync(int arrives, params DeviceStatus[] statuses)
    {
        _clock.AdjustTime(new DateTimeOffset(At(arrives)));
        await _decomposer.DecomposeBatchAsync([.. statuses], null, WriteOrigin.Live);
    }

    private async Task UploadEachAsync(params (int Arrives, DeviceStatus Status)[] uploads)
    {
        foreach (var (arrives, status) in uploads)
            await UploadAsync(arrives, status);
    }

    /// <summary>Uploads <paramref name="statuses"/> as they are sent, or in one upload as the last is.</summary>
    private Task UploadAsync(DeviceStatus[] statuses, bool oneUpload)
    {
        static int Minute(DeviceStatus status) =>
            (int)(DateTimeOffset.FromUnixTimeMilliseconds(status.Mills).UtcDateTime - T).TotalMinutes;
        return oneUpload
            ? UploadAsync(Minute(statuses[^1]), statuses)
            : UploadEachAsync([.. statuses.Select(s => (Minute(s), s))]);
    }

    private async Task<List<(DateTime Start, DateTime? End)>> SuspensionsAsync() =>
        [.. (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false))
            .Where(s => s.State == PumpModeState.Suspended.ToString())
            .Select(s => (s.StartTimestamp, s.EndTimestamp))];

    /// <summary>
    /// The suspensions after the spans are deleted and the uploads the rebuild does not leave out are folded again in the
    /// order they arrived (<see cref="PumpModeSpanRefold"/>).
    /// </summary>
    private async Task<List<(DateTime Start, DateTime? End)>> RebuiltAsync()
    {
        await _context.StateSpans.ExecuteUpdateAsync(set => set.SetProperty(s => s.SupersededById, (Guid?)null));
        await _context.StateSpans.ExecuteDeleteAsync();
        _context.ChangeTracker.Clear();
        var stored = await _context.PumpSnapshots.AsNoTracking()
            .OrderBy(p => p.SysCreatedAt).Select(p => new { p.Id, p.SysCreatedAt }).ToListAsync();
        var changes = await _decomposer.GetPumpModeTransitionsAsync(At(-Hour), null, stored[^1].SysCreatedAt);
        foreach (var upload in stored.GroupBy(p => p.SysCreatedAt))
        {
            if (upload.Any(p => changes.Contains(p.Id)))
                await _decomposer.ReplayPumpModesAsync(
                    [.. upload.Select(p => p.Id)], WriteOrigin.Backfill, rebuilt: PumpFoldSpans.Suspensions);
        }

        return await SuspensionsAsync();
    }
}
