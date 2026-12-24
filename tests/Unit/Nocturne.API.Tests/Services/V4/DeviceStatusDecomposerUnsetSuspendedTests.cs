using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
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
/// (<see cref="ReportedSuspensions"/>).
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

    public DeviceStatusDecomposerUnsetSuspendedTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001")).WithClock(_clock);
        _context = _db.CreateContext();
        var contexts = new TestNocturneDbContextFactory(_context);
        var audit = new AuditContext { IsSystem = true };
        _spans = new StateSpanRepository(contexts, Mock.Of<IDuplicateLinker>(), audit, NullLogger<StateSpanRepository>.Instance);
        _decomposer = DeviceStatusDecomposerDoubles.Stored(
            contexts, audit,
            stateSpans: new StateSpanService(_spans, NullLogger<StateSpanService>.Instance),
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
        await _context.StateSpans.ExecuteDeleteAsync();
        _context.ChangeTracker.Clear();
        var stored = await _context.PumpSnapshots.AsNoTracking()
            .OrderBy(p => p.SysCreatedAt).Select(p => new { p.Id, p.SysCreatedAt }).ToListAsync();
        var changes = await _decomposer.GetPumpModeTransitionsAsync(At(-Hour), null, stored[^1].SysCreatedAt);
        foreach (var upload in stored.GroupBy(p => p.SysCreatedAt))
        {
            if (upload.Any(p => changes.Contains(p.Id)))
                await _decomposer.ReplayPumpModesAsync([.. upload.Select(p => p.Id)], WriteOrigin.Backfill);
        }

        return await SuspensionsAsync();
    }
}
