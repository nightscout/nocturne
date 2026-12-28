using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The running mode in the status text of AAPS, folded through the real store into the pump modes and suspensions.
/// Each history is folded a status at a time, in one upload, and again after the spans are deleted.
/// </summary>
[Trait("Category", "Unit")]
public class DeviceStatusDecomposerAapsModeTests : IDisposable
{
    private const string Closed = "Closed Loop";
    private const string Phone = "openaps://phone";
    private const int Day = 24 * 60;

    private static readonly DateTime T = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(T.AddDays(-1)));
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly StateSpanRepository _spans;
    private readonly DeviceStatusDecomposer _decomposer;

    public DeviceStatusDecomposerAapsModeTests()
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
            pump: new PumpSnapshotRepository(contexts, audit, NullLogger<PumpSnapshotRepository>.Instance));
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static DeviceStatus Status(int at, string? text, string device = Phone, string? mode = null) => new()
    {
        Id = $"{device}-{at}",
        Mills = new DateTimeOffset(T.AddMinutes(at)).ToUnixTimeMilliseconds(),
        Device = device,
        Pump = new PumpStatus { Reservoir = 50, PumpMode = mode, Status = text is null ? null : new PumpStatusDetails { Status = text } },
    };

    private async Task UploadAsync(int arrives, params DeviceStatus[] statuses)
    {
        _clock.AdjustTime(new DateTimeOffset(T.AddMinutes(arrives)));
        await _decomposer.DecomposeBatchAsync([.. statuses], null, WriteOrigin.Live);
    }

    private static int Minute(DeviceStatus status) => Minute(DateTimeOffset.FromUnixTimeMilliseconds(status.Mills).UtcDateTime);

    private static int Minute(DateTime at) => (int)(at - T).TotalMinutes;

    private async Task<string> SpansAsync() => string.Join(", ",
        (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false))
            .Where(s => s.EndTimestamp != s.StartTimestamp)
            .Select(s => $"{s.State} {Minute(s.StartTimestamp)}-{(s.EndTimestamp is { } end ? Minute(end).ToString() : "")}"));

    private async Task<string> RebuiltAsync()
    {
        await _context.StateSpans.ExecuteDeleteAsync();
        _context.ChangeTracker.Clear();
        var stored = await _context.PumpSnapshots.AsNoTracking()
            .OrderBy(p => p.SysCreatedAt).Select(p => new { p.Id, p.SysCreatedAt }).ToListAsync();
        var changes = await _decomposer.GetPumpModeTransitionsAsync(T.AddDays(-1), null, stored[^1].SysCreatedAt);
        foreach (var upload in stored.GroupBy(p => p.SysCreatedAt))
        {
            if (upload.Any(p => changes.Contains(p.Id)))
                await _decomposer.ReplayPumpModesAsync([.. upload.Select(p => p.Id)], WriteOrigin.Backfill);
        }

        return await SpansAsync();
    }

    private async Task AssertFoldsAsync(string expected, bool oneUpload, params DeviceStatus[] statuses)
    {
        if (oneUpload)
        {
            await UploadAsync(Minute(statuses[^1]), statuses);
        }
        else
        {
            foreach (var status in statuses)
                await UploadAsync(Minute(status), status);
        }

        (await SpansAsync()).Should().Be(expected);
        await UploadAsync(Minute(statuses[^1]) + 1, statuses);
        (await SpansAsync()).Should().Be(expected, "statuses sent again change nothing");
        (await RebuiltAsync()).Should().Be(expected, "a rebuild makes what the live fold made");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task EachRunningModeIsAPumpModeUntilTheNext(bool oneUpload) => AssertFoldsAsync(
        "Automatic 0-10, Limited 10-15, Manual 15-20, Off 20-25, Automatic 25-", oneUpload,
        Status(0, Closed), Status(5, Closed), Status(10, "Low Glucose Suspend"), Status(15, "Open Loop"),
        Status(20, "Pump disconnected"), Status(25, "Zamknięta pętla"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task APumpSuspensionIsASuspensionThatTheNextModeEnds(bool oneUpload) => AssertFoldsAsync(
        "Automatic 0-5, Suspended 5-15, Automatic 15-", oneUpload,
        Status(0, Closed), Status(5, "Pump suspended"), Status(10, "Pump suspended"), Status(15, Closed));

    [Theory]
    [InlineData("Loop suspended")]
    [InlineData("Disabled loop")]
    [InlineData("Superbolus")]
    public Task AStoppedLoopEndsTheModeAndOpensNone(string text) => AssertFoldsAsync(
        "Automatic 0-5, Automatic 15-", oneUpload: false,
        Status(0, Closed), Status(5, text), Status(10, text), Status(15, Closed));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AnUnknownTextEndsTheModeUntilAKnownOneArrives(bool oneUpload) => AssertFoldsAsync(
        "Automatic 0-5, Automatic 15-", oneUpload,
        Status(0, Closed), Status(5, "Lazo nuevo"), Status(10, "Lazo nuevo"), Status(15, Closed));

    [Fact]
    public Task AStatusWithNoTextChangesNothing() => AssertFoldsAsync(
        "Automatic 0-15, Manual 15-", oneUpload: false,
        Status(0, Closed), Status(5, null), Status(10, Closed), Status(15, "Open Loop"));

    [Fact]
    public Task TheTextOfAnotherUploaderEndsNoMode() => AssertFoldsAsync(
        "Automatic 0-20", oneUpload: false,
        Status(0, Closed), Status(5, "normal", "trio"), Status(10, Closed), Status(14, "normal", "trio"), Status(15, "normal", "trio"), Status(20, "Lazo nuevo"));

    [Fact]
    public Task AnUnknownTextOfANewPhoneEndsTheMode() => AssertFoldsAsync(
        "Automatic 0-10", oneUpload: false,
        Status(0, Closed), Status(5, Closed, "openaps://new"), Status(10, "Lazo nuevo", "openaps://new"));

    [Fact]
    public Task AnUnknownTextEndsNoModeThatAConnectorReported() => AssertFoldsAsync(
        "Automatic 0-", oneUpload: false,
        Status(0, "normal", "pump", mode: "Automatic"), Status(5, "other", "pump"));

    [Theory]
    [InlineData(Day, "")]
    [InlineData(Day + 1, "Automatic 1441-")]
    public async Task AModeReportedAgainAfterADayOfSilenceOpensASpan(int at, string expected)
    {
        await UploadAsync(0, Status(0, Closed));
        await _context.StateSpans.ExecuteDeleteAsync();
        _context.ChangeTracker.Clear();

        await UploadAsync(at, Status(at, Closed));

        (await SpansAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task ALateStoppedLoopIsLeftOutOfTheMode()
    {
        await UploadAsync(0, Status(0, Closed));
        await UploadAsync(10, Status(10, Closed));
        await UploadAsync(11, Status(5, "Loop suspended"));

        (await SpansAsync()).Should().Be("Automatic 0-5, Automatic 10-");
    }

    [Fact]
    public async Task TheStatusReadsBackAsItWasSent()
    {
        await UploadAsync(0, Status(0, "Pompa wstrzymana"));

        var stored = await _context.PumpSnapshots.AsNoTracking().SingleAsync();
        stored.PumpStatus.Should().Be("Pompa wstrzymana");
        stored.Suspended.Should().BeNull();
        stored.PumpMode.Should().BeNull();
    }
}
