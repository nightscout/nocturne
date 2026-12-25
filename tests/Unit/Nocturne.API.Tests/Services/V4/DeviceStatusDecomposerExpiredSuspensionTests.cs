using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// Pump statuses that arrive after a suspension expired (<see cref="ExpiredSuspensions"/>), through the real store. A
/// status is its letter, <c>S</c> for suspended, <c>D</c> for delivering and <c>U</c> for one that does not say, and the
/// hour its source sent it, with the pump clock after an <c>@</c> when that is another. Uploads are separated by a bar,
/// each with the hour it arrives.
/// </summary>
[Trait("Category", "Unit")]
public class DeviceStatusDecomposerExpiredSuspensionTests
{
    private const string Expired = "0 S0 | 10 U10 | 25 U25";

    /// <summary>What each history leaves, live, sent again and rebuilt.</summary>
    [Theory]
    // The backlog of the app that said suspended, in one upload, one by one, and newest first.
    [InlineData($"{Expired} | 27 S1 S9 S11 S20 S26", "0-10 11-open")]
    [InlineData($"{Expired} | 27 S1 | 27:01 S9 | 27:02 S11 | 27:03 S20 | 27:04 S26", "0-10 11-open")]
    [InlineData($"{Expired} | 27 S26 | 27:01 S20 | 27:02 S11 | 27:03 S9 | 27:04 S1", "0-10 11-20 20-26 26-open")]
    [InlineData($"{Expired} | 27 S1 S11 S26 | 28 S28 | 30 D30", "0-10 11-30")]
    // The pump said suspended again before the backlog came.
    [InlineData($"{Expired} | 40 S40 | 41 S11 S20 S30 S39", "0-10 11-40 40-open")]
    [InlineData($"{Expired} | 40 S40 | 41 S11 | 41:01 S20 | 41:02 S30 | 41:03 S39", "0-10 11-25 30-40 40-open")]
    // The status that gave the end was sent after it, so the end counts it.
    [InlineData($"{Expired} | 26 S5", "0-10")]
    [InlineData("0 S0 | 5 S5 | 5:02 S5:02 | 5:05 U5:05@4:50 | 29:10 D29:10 | 30 S5", "0-4:50")]
    [InlineData("0 S0 | 5 S5 | 5:02 S5:02 | 5:05 U5:05@4:50 | 29:10 U29:10 | 30 S5", "0-4:50")]
    // The pump clock of the status that gave the end is behind, or ahead.
    [InlineData("0 S0 | 10 U10@9:50 | 25 U25 | 25:01 S9:55 | 25:02 S10:05 | 26 S26 | 27 D27", "0-9:50 10:05-27")]
    [InlineData("0 S0 | 10 U10@10:03 | 25 U25 | 25:01 S10:01 | 25:02 S10:05 | 26 S26", "0-10:03 10:05-open")]
    // Delivering statuses that arrive after the one that opened the second suspension, newest first.
    [InlineData($"{Expired} | 26 S23 | 26:01 D22 | 26:02 D16 | 26:03 D12", "0-10 23-open")]
    [InlineData($"{Expired} | 26 S11 S23 | 26:01 D22 | 26:02 D16 | 26:03 D12", "0-10 11-12 23-open")]
    [InlineData($"{Expired} | 26 S20 | 27 D15 | 28 D3", "0-3 20-open")]
    // The end is the limit of an expiry, a day after the start or at the last suspended status, and counts none after it.
    [InlineData("0 S0 | 5 S5 | 20 S20 | 44:05 U44:05 | 44:10 S30 | 44:11 S31", "0-24 30-open")]
    [InlineData("0 S0 | 5 S5 | 20 S20 | 44:05 U44:05 | 44:10 S20", "0-24")]
    [InlineData("0 S0 | 15 S15 | 30 S30 | 54:05 U54:05 | 55 S31 | 56 S30", "0-30 31-open")]
    // The second suspension expires as the first did.
    [InlineData($"{Expired} | 26 S11 | 36 U36", "0-10 11-25")]
    [InlineData($"{Expired} | 26 S11 | 36 U36 | 37 S12 | 38 S26", "0-10 11-25 26-open")]
    // The next status, which opens a suspension too, comes more than a day after the late one.
    [InlineData("0 S0 | 72 S72 | 73 S30", "0-24 30-54 72-open")]
    [InlineData("0 D0 | 45 S45 | 45:05 S6", "6-30 45-open")]
    [InlineData("0 D0 | 60 S60 | 60:05 S30 | 60:10 D60:10", "30-54 60-60:10")]
    // A suspended status that the end counted opens when that end is cut, up to the delivering one stored after it.
    [InlineData("0 S0 | 27 D27 | 28 S24 | 29 D1", "0-1 24-27")]
    [InlineData("0 S0 | 10 U10@9:50 | 26 D26 | 27 S9:55 | 28 D3", "0-3 9:55-26")]
    // A late delivering status cuts at its own time, and what is suspended after it stays.
    [InlineData("0 S0 | 44:05 U44:05 | 45 D1", "0-1")]
    [InlineData("0 S0 | 5 S5 | 10 S10 | 15 S15 | 20 S20 | 44:05 U44:05 | 45 D1", "0-1 5-24")]
    [InlineData("0 S0 | 5 S5 | 10 S10 | 15 S15 | 20 S20 | 44:05 U44:05 | 45 D21", "0-21")]
    [InlineData("0 S0 | 5 S5 | 9 S9 | 10 U10 | 34 U34 | 35 D6", "0-6 9-10")]
    [InlineData("0 S0 | 15 S15 | 30 S30 | 54:05 U54:05 | 55 D16", "0-16 30-54")]
    [InlineData("0 S0 | 5 S5 | 15 S15 | 44:05 U44:05 | 50 D7 S30", "0-7 15-24 30-open")]
    [InlineData($"{Expired} | 40 S40 | 41 D12 S13 S14", "0-10 13-25 40-open")]
    [InlineData($"{Expired} | 26 S5 | 26:10 S26:05", "0-10 26:05-open")]
    // What a cut leaves of an expired suspension is known as expired too.
    [InlineData("0 S0 | 5 S5 | 44:05 U44:05 | 45 D1 | 45:01 D7", "0-1 5-7")]
    [InlineData("0 S0 | 5 S5 | 44:05 U44:05 | 45 D7 | 45:01 D1", "0-1 5-7")]
    [InlineData("0 S0 | 5 S5@5:10 | 44:05 U44:05 | 45 D1 | 45:01 D7", "0-1 5:10-7")]
    [InlineData("0 S0 | 5 S5 | 44:05 U44:05 | 45 D1 | 46 S30 | 46:05 S46:05", "0-1 5-24 30-open")]
    public async Task LateStatuses_GiveTheseSuspensions(string uploads, string expected)
    {
        using var pump = new Pump();

        await pump.ArriveAsync(uploads);

        (await pump.SuspensionsAsync()).Should().Be(expected);
        await pump.ArriveAsync(string.Join(" | ", uploads.Split(" | ").Select(u => $"90 {u[(u.IndexOf(' ') + 1)..]}")));
        (await pump.SuspensionsAsync()).Should().Be(expected, "a status sent again changes nothing");
        (await pump.RebuiltAsync()).Should().Be(expected, "a rebuild gives what the live fold gave");
    }

    private const string ExpiredByADelivering = "0 S0 | 10 U10 | 34:30 D34:30";
    private const string ExpiredByAClockBehind = "0 S0 | 10 U10@9:50 | 26 D26";
    private const string ExpiredByASuspended = "0 S0 | 45 S45";
    private const string ExpiredAtItsLimit = "0 S0 | 5 S5 | 15 S15 | 44:05 U44:05";

    public static TheoryData<string, string> LateStatuses
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var late in AfterTheEnd)
            {
                data.Add(Expired, late);
                data.Add(ExpiredByADelivering, late);
            }

            foreach (var late in AroundTheLimit)
                data.Add(ExpiredAtItsLimit, late);
            foreach (var late in AroundAnEndByAClockBehind)
                data.Add(ExpiredByAClockBehind, late);
            foreach (var late in BeforeANewOne)
                data.Add(ExpiredByASuspended, late);
            return data;
        }
    }

    private static readonly string[] AroundTheLimit =
        ["D1 D7", "D1 D7 D16", "D7 S30", "D16 S20 D22", "S26 D28 S30", "D1 S10 D12 S40", "S30 D31 S46"];

    private static readonly string[] AroundAnEndByAClockBehind = ["S9:55 D3", "S9:55 S10:05 D3", "S9:55 D3 D20"];

    private static readonly string[] BeforeANewOne = ["S30", "S19 S20", "S10 S12 S40", "S5 D19 S20", "S26 U30 D31"];

    private static readonly string[] AfterTheEnd =
    [
        "S11 S20",
        "S5 S12 S26",
        "S11 D15 S20",
        "S9 S11 D12 S23",
        "S23 D22 D16 D12",
        "S11 S26 D27",
        "S11 D13 S14 D15",
        "D3 S11 S20 D21",
        "S8 D9 S11 U12",
        "S11@10:55 D12@11:55 S13@12:55",
        "S11@11:20 D12@12:20 S13@13:20",
    ];

    /// <summary>
    /// Every order of arrival, one by one and in one upload: no time is suspended from a delivering status until a
    /// suspended one or more than a day after the last suspended one, the pump reads as suspended when the newest status that says does, a status sent again changes
    /// nothing, and a rebuild gives the same suspended time.
    /// </summary>
    [Theory]
    [MemberData(nameof(LateStatuses))]
    public async Task LateStatuses_InEveryOrder_SuspendNoTimeAStatusSaysThePumpDelivered(string stored, string late)
    {
        var statuses = late.Split(' ');
        var all = statuses.Concat(stored.Split(' ').Where(s => s[0] is 'S' or 'D')).ToList();
        var orders = Permutations(statuses)
            .Select(order => string.Join(" | ", order.Select((s, i) => $"{50 + i} {s}")))
            .Append($"50 {late}");
        foreach (var order in orders)
        {
            using var pump = new Pump();
            var arrived = new List<string>();
            foreach (var upload in $"{stored} | {order}".Split(" | "))
            {
                await pump.ArriveAsync(upload);
                arrived.AddRange(upload.Split(' ')[1..]);
                NoneIsSuspendedADayAfterTheLastSuspendedStatus(await pump.SpansAsync(), arrived, order);
            }

            var spans = await pump.SpansAsync();
            foreach (var delivering in statuses.Where(s => s[0] == 'D'))
            {
                var from = Pump.ClockOf(delivering);
                var until = all.Where(s => s[0] == 'S').Select(Pump.ClockOf).Where(at => at > from)
                    .Append(int.MaxValue).Min();
                spans.Should().NotContain(
                    s => s.Start < until && (s.End ?? int.MaxValue) > from && s.End != s.Start, "{0} says {1}", delivering, order);
            }

            var newest = all.Where(s => s[0] != 'U').MaxBy(Pump.ClockOf)!;
            spans.Any(s => s.End is null).Should().Be(
                newest[0] == 'S' && (statuses.Contains(newest) || stored.EndsWith(newest, StringComparison.Ordinal)), "the newest status is {0} of {1}, and only a late one has not expired",
                newest, order);

            var suspended = Pump.Joined(spans);
            await pump.ArriveAsync(string.Join(" | ", statuses.Select(s => $"60 {s}")));
            Pump.Joined(await pump.SpansAsync()).Should().Be(suspended, "a status sent again changes nothing after {0}", order);
            await pump.RebuiltAsync();
            Pump.Joined(await pump.SpansAsync()).Should().Be(suspended, "a rebuild gives what the live fold gave for {0}", order);
        }
    }

    private static void NoneIsSuspendedADayAfterTheLastSuspendedStatus(
        IReadOnlyList<(int Start, int? End)> spans, List<string> arrived, string order)
    {
        var suspended = arrived.Where(s => s[0] == 'S').Select(Pump.ClockOf).Order().ToList();
        foreach (var (start, end) in spans.Where(s => s.End > s.Start))
        {
            int[] confirmed = [suspended.Last(at => at <= start), .. suspended.Where(at => at > start && at < end), end!.Value];
            confirmed.Zip(confirmed.Skip(1), (from, to) => to - from).Max().Should().BeLessThanOrEqualTo(
                24 * 60, "{0}-{1} after {2} of {3}", start, end, string.Join(' ', arrived), order);
        }
    }

    /// <summary>
    /// A suspension that expired before an expired end was marked (<see cref="StateSpanMetadataExtensions.ExpiredEndKey"/>)
    /// is known by the statuses around its end.
    /// </summary>
    [Theory]
    [InlineData(Expired, "27 D3", "0-3")]
    [InlineData(Expired, "27 S5", "0-10")]
    [InlineData(Expired, "27 S11", "0-10 11-open")]
    [InlineData(Expired, "27 U8", "0-8")]
    [InlineData("0 S0 | 72 U72", "73 U10", "0-10")]
    [InlineData("0 S0 | 72 U72", "73 D10", "0-10")]
    [InlineData(ExpiredAtItsLimit, "50 D7", "0-7 15-24")]
    public async Task AnUnmarkedEndOfAnExpiry_IsCorrectedAsAMarkedOne(string stored, string late, string expected)
    {
        using var pump = new Pump();
        await pump.ArriveAsync(stored);
        await pump.ForgetMarksAsync();

        await pump.ArriveAsync(late);

        (await pump.SuspensionsAsync()).Should().Be(expected);
    }

    /// <summary>A person deleted or ended the suspension the late statuses opened, so those after it open none.</summary>
    [Theory]
    [InlineData("26 S11", true, "27 S20 | 28 S27 | 29 S11", "0-10")]
    [InlineData("26 S11", false, "27 S20 | 28 S27 | 29 S11", "0-10 11-15")]
    [InlineData("26 S26", true, "27 S20 | 28 S11 | 29 S29", "0-10")]
    [InlineData("26 S23", true, "27 S20 S11 S12", "0-10")]
    public async Task ASecondSuspensionAPersonCorrected_IsNotOpenedAgain(
        string opening, bool delete, string after, string expected)
    {
        using var pump = new Pump();
        await pump.ArriveAsync($"{Expired} | {opening}");

        await pump.CorrectOpenAsync(delete, endedAt: 15 * 60);
        await pump.ArriveAsync(after);

        (await pump.SuspensionsAsync()).Should().Be(expected);
    }

    /// <summary>A person ended the suspension, so its end is no expiry's: no status opens a second or cuts it.</summary>
    [Theory]
    [InlineData("27 S20")]
    [InlineData("27 D3")]
    public async Task ASuspensionAPersonEnded_KeepsItsEnd(string late)
    {
        using var pump = new Pump();
        await pump.ArriveAsync("0 S0 | 10 U10");
        await pump.CorrectOpenAsync(delete: false, endedAt: 8 * 60);

        await pump.ArriveAsync($"25 U25 | {late}");

        (await pump.SuspensionsAsync()).Should().Be("0-8");
    }

    /// <summary>A person ends the suspension exactly a day after one of its statuses, which is not the limit of an expiry.</summary>
    [Theory]
    [InlineData("31 S31")]
    [InlineData("31 D9")]
    public async Task ASuspensionAPersonEndedADayAfterAStatusOfIt_KeepsItsEnd(string late)
    {
        using var pump = new Pump();
        await pump.ArriveAsync("0 S0 | 6 S6 | 20 S20 | 29 S29");
        await pump.CorrectOpenAsync(delete: false, endedAt: 30 * 60);

        await pump.ArriveAsync(late);

        (await pump.SuspensionsAsync()).Should().Be("0-30");
    }

    private static IEnumerable<string[]> Permutations(string[] events) =>
        events.Length <= 1
            ? [events]
            : events.SelectMany((first, i) =>
                Permutations([.. events.Where((_, other) => other != i)]).Select(rest => (string[])[first, .. rest]));

    private sealed class Pump : IDisposable
    {
        private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        private static readonly DateTime T = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

        private readonly FakeTimeProvider _clock = new(new DateTimeOffset(T.AddDays(-1)));
        private readonly SqliteTestDatabase _db;
        private readonly NocturneDbContext _context;
        private readonly AuditContext _audit = new();
        private readonly StateSpanRepository _spans;
        private readonly DeviceStatusDecomposer _decomposer;

        public Pump()
        {
            _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", new MutationAuditInterceptor()).WithClock(_clock);
            _context = _db.CreateContext();
            var contexts = new TestNocturneDbContextFactory(_context);
            _spans = new StateSpanRepository(contexts, Mock.Of<IDuplicateLinker>(), _audit, NullLogger<StateSpanRepository>.Instance);
            _decomposer = DeviceStatusDecomposerDoubles.Stored(
                contexts, _audit,
                stateSpans: new StateSpanService(_spans, NullLogger<StateSpanService>.Instance),
                time: _clock,
                pump: new PumpSnapshotRepository(contexts, _audit, NullLogger<PumpSnapshotRepository>.Instance));
        }

        public void Dispose()
        {
            _context.Dispose();
            _db.Dispose();
        }

        public async Task ArriveAsync(string uploads)
        {
            foreach (var upload in uploads.Split(" | "))
            {
                var parts = upload.Split(' ');
                _clock.AdjustTime(new DateTimeOffset(T.AddMinutes(MinuteOf(parts[0])).AddSeconds(1)));
                await _decomposer.DecomposeBatchAsync([.. parts[1..].Select(StatusOf)], null, WriteOrigin.Live);
            }
        }

        /// <summary>The minute the pump's clock gives a status.</summary>
        public static int ClockOf(string status) => MinuteOf(status[1..].Split('@')[^1]);

        private static int MinuteOf(string hour)
        {
            var parts = hour.Split(':');
            return (int.Parse(parts[0], CultureInfo.InvariantCulture) * 60)
                + (parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0);
        }

        private static DeviceStatus StatusOf(string status) => new()
        {
            Id = status,
            Mills = new DateTimeOffset(T.AddMinutes(MinuteOf(status[1..].Split('@')[0]))).ToUnixTimeMilliseconds(),
            Device = status[0] == 'U' ? "openaps://aaps" : "openaps://trio",
            Pump = new PumpStatus
            {
                Clock = T.AddMinutes(ClockOf(status)).ToString("o", CultureInfo.InvariantCulture),
                Status = status[0] == 'U' ? null : new PumpStatusDetails { Suspended = status[0] == 'S' },
            },
        };

        /// <summary>Deletes the open suspension, or ends it, as a person does.</summary>
        public async Task CorrectOpenAsync(bool delete, int endedAt)
        {
            var span = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode)).Single(s => s.EndTimestamp is null);
            _context.ActingAs(_audit);
            if (delete)
            {
                (await _spans.DeleteStateSpanAsync(span.Id!, WriteOrigin.Live)).Should().ContainSingle();
                return;
            }

            span.EndTimestamp = T.AddMinutes(endedAt);
            (await _spans.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live)).Should().NotBeNull();
        }

        public async Task ForgetMarksAsync()
        {
            (await _context.StateSpans.Where(s => s.MetadataJson != null)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.MetadataJson, (string?)null))).Should().BePositive();
            _context.ChangeTracker.Clear();
        }

        public async Task<IReadOnlyList<(int Start, int? End)>> SpansAsync() =>
            [.. (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false))
                .Select(s => (Minute(s.StartTimestamp), s.EndTimestamp is { } end ? Minute(end) : (int?)null))
                .Order()];

        public async Task<string> SuspensionsAsync() => Text(await SpansAsync());

        /// <summary>
        /// The suspensions after the spans are deleted and the uploads <see cref="PumpModeSpanRefold"/> does not leave out
        /// are folded again in the order they arrived.
        /// </summary>
        public async Task<string> RebuiltAsync()
        {
            await _context.StateSpans.ExecuteUpdateAsync(set => set.SetProperty(s => s.SupersededById, (Guid?)null));
            await _context.StateSpans.ExecuteDeleteAsync();
            _context.ChangeTracker.Clear();
            var stored = await _context.PumpSnapshots.AsNoTracking()
                .OrderBy(p => p.SysCreatedAt).Select(p => new { p.Id, p.SysCreatedAt }).ToListAsync();
            var changes = await _decomposer.GetPumpModeTransitionsAsync(T.AddHours(-1), null, stored[^1].SysCreatedAt);
            foreach (var upload in stored.GroupBy(p => p.SysCreatedAt))
            {
                if (upload.Any(p => changes.Contains(p.Id)))
                    await _decomposer.ReplayPumpModesAsync(
                        [.. upload.Select(p => p.Id)], WriteOrigin.Backfill, rebuilt: PumpFoldSpans.Suspensions);
            }

            return await SuspensionsAsync();
        }

        /// <summary>The time the spans cover, with spans that touch or overlap as one.</summary>
        public static string Joined(IReadOnlyList<(int Start, int? End)> spans)
        {
            var joined = new List<(int Start, int? End)>();
            foreach (var span in spans.Where(s => s.End != s.Start))
            {
                if (joined.Count > 0 && joined[^1] is var last && (last.End is null || last.End >= span.Start))
                    joined[^1] = (last.Start, last.End is null || span.End is null ? null : Math.Max(last.End.Value, span.End.Value));
                else
                    joined.Add(span);
            }

            return Text(joined);
        }

        private static string Text(IReadOnlyList<(int Start, int? End)> spans) =>
            string.Join(' ', spans.Select(s => $"{Hour(s.Start)}-{(s.End is { } end ? Hour(end) : "open")}"));

        private static string Hour(int minute) => minute % 60 == 0 ? $"{minute / 60}" : $"{minute / 60}:{minute % 60:00}";

        private static int Minute(DateTime at) => (int)(at - T).TotalMinutes;
    }
}
