using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// One history of suspends and resumes, told by treatments and by device statuses through the real store, in every
/// order of arrival: the spans or the suspended time <see cref="PumpSuspensionFold"/> promises for each.
/// </summary>
[Trait("Category", "Unit")]
public class PumpSuspensionFoldSequenceTests
{
    private static readonly DateTime T = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    public enum Source
    {
        Treatments,
        Statuses,
    }

    /// <summary>The histories, each event as its letter and minute, and the suspended time they leave.</summary>
    private static readonly (string[] Events, (int, int)[] Expected)[] NoSuspendRepeated =
    [
        (["S0", "R20", "R40"], [(0, 20)]),
        (["S0", "R40", "S50", "R60"], [(0, 40), (50, 60)]),
    ];

    private static readonly (string[] Events, (int, int)[] Expected)[] ASuspendRepeated =
    [
        (["S0", "S20", "R40"], [(0, 40)]),
        (["S0", "S20", "S30", "R40"], [(0, 40)]),
    ];

    public static TheoryData<Source, string, string> OrdersWithNoSuspendRepeated => Orders(NoSuspendRepeated);

    public static TheoryData<Source, string, string> OrdersWithASuspendRepeated => Orders(ASuspendRepeated);

    [Theory]
    [MemberData(nameof(OrdersWithNoSuspendRepeated))]
    public async Task WithNoSuspendRepeated_EveryOrderGivesTheSameSpans(Source source, string arrivals, string expected)
    {
        using var pump = new Pump(source);

        await pump.ArriveLateAsync(arrivals.Split(' '));

        Text(await pump.SuspensionsAsync()).Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(OrdersWithASuspendRepeated))]
    public async Task WithASuspendRepeated_EveryOrderGivesTheSameSuspendedTime(Source source, string arrivals, string expected)
    {
        using var pump = new Pump(source);

        await pump.ArriveLateAsync(arrivals.Split(' '));

        Text(Joined(await pump.SuspensionsAsync())).Should().Be(expected);
    }

    /// <summary>
    /// A late resume cuts a suspension that covered two stored suspends. The first opens the rest of it, and the
    /// second adds nothing to that.
    /// </summary>
    [Theory]
    [InlineData(Source.Treatments)]
    [InlineData(Source.Statuses)]
    public async Task ALateResume_CuttingASuspensionThatCoveredTwoSuspends_KeepsTheTimeFromTheFirst(Source source)
    {
        using var pump = new Pump(source);

        await pump.ArriveLateAsync("S0", "R60", "S50", "S55", "R40");

        Text(await pump.SuspensionsAsync()).Should().Be("0-40 50-60");
    }

    /// <summary>
    /// A resume while two suspensions that started together are open, one of another writer, both ended in the store
    /// by one dated a day ahead: it ends the ahead one at its own start and both of the others at its own time, and
    /// leaves one a person ended. The records nearest the resume do not hold the suspend.
    /// </summary>
    [Theory]
    [InlineData(Source.Treatments)]
    [InlineData(Source.Statuses)]
    public async Task AResume_EndsEveryOpenSuspension_AndOnlyThose(Source source)
    {
        const int dayAhead = 24 * 60;
        using var pump = new Pump(source);
        await pump.StoreOtherSuspensionAsync("ended-by-hand", arrived: -30, start: -30);
        await pump.EndByHandAsync("ended-by-hand", at: -10);
        await pump.ArriveAsync(0, "S0");
        await pump.StoreOtherSuspensionAsync("beside", arrived: 1, start: 0);
        await pump.StoreOtherSuspensionAsync("ahead", arrived: 5, start: dayAhead);
        if (source == Source.Statuses)
            await pump.ArriveAsync(20, "S20");

        await pump.ArriveAsync(30, "R30");

        Text(await pump.SuspensionsAsync()).Should().Be($"-30--10 0-30 0-30 {dayAhead}-{dayAhead}");
    }

    /// <summary>A late resume inside a suspension a person ended leaves that end.</summary>
    [Theory]
    [InlineData(Source.Treatments)]
    [InlineData(Source.Statuses)]
    public async Task ALateResume_InsideASuspensionEndedByHand_LeavesItsEnd(Source source)
    {
        using var pump = new Pump(source);
        await pump.ArriveAsync(0, "S0");
        await pump.EndByHandAsync(null, at: 120);

        await pump.ArriveAsync(180, "R60");

        Text(await pump.SuspensionsAsync()).Should().Be("0-120");
    }

    private static TheoryData<Source, string, string> Orders((string[] Events, (int, int)[] Expected)[] histories)
    {
        var data = new TheoryData<Source, string, string>();
        foreach (var source in Enum.GetValues<Source>())
        {
            foreach (var (events, expected) in histories)
            {
                foreach (var order in Permutations(events))
                    data.Add(source, string.Join(' ', order), Text([.. expected.Select(e => (e.Item1, (int?)e.Item2))]));
            }
        }

        return data;
    }

    private static IEnumerable<string[]> Permutations(string[] events) =>
        events.Length <= 1
            ? [events]
            : events.SelectMany((first, i) =>
                Permutations([.. events.Where((_, other) => other != i)]).Select(rest => (string[])[first, .. rest]));

    private static string Text(IReadOnlyList<(int Start, int? End)> spans) =>
        string.Join(' ', spans.Select(s => $"{s.Start}-{s.End?.ToString() ?? "open"}"));

    /// <summary>The time the spans cover, with spans that touch or overlap as one.</summary>
    private static List<(int Start, int? End)> Joined(IReadOnlyList<(int Start, int? End)> spans)
    {
        var joined = new List<(int Start, int? End)>();
        foreach (var span in spans)
        {
            if (joined.Count > 0 && joined[^1] is var last && (last.End is null || last.End >= span.Start))
                joined[^1] = (last.Start, last.End is null || span.End is null ? (int?)null : Math.Max(last.End.Value, span.End.Value));
            else
                joined.Add(span);
        }

        return joined;
    }

    /// <summary>One pump whose suspends (<c>S</c>) and resumes (<c>R</c>), each at a minute, one source reports.</summary>
    private sealed class Pump : IDisposable
    {
        private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

        private readonly Source _source;
        private readonly FakeTimeProvider _clock = new(new DateTimeOffset(T.AddDays(-1)));
        private readonly SqliteTestDatabase _db;
        private readonly NocturneDbContext _context;
        private readonly StateSpanRepository _spans;
        private readonly TreatmentDecomposer _treatments;
        private readonly DeviceStatusDecomposer _statuses;

        public Pump(Source source)
        {
            _source = source;
            _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId).WithClock(_clock);
            _context = _db.CreateContext();
            var contexts = new TestNocturneDbContextFactory(_context);
            var dedup = Mock.Of<IDuplicateLinker>();
            var audit = new AuditContext();
            _spans = new StateSpanRepository(contexts, dedup, audit, NullLogger<StateSpanRepository>.Instance);
            var service = new StateSpanService(_spans, NullLogger<StateSpanService>.Instance);
            _treatments = TreatmentDecomposerDoubles.Stored(contexts, dedup, audit, stateSpans: service, time: _clock);
            _statuses = DeviceStatusDecomposerDoubles.Stored(contexts, audit, stateSpans: service, time: _clock);
        }

        public void Dispose()
        {
            _context.Dispose();
            _db.Dispose();
        }

        /// <summary>Sends each event on its own, all after the last of them happened.</summary>
        public async Task ArriveLateAsync(params string[] events)
        {
            foreach (var (pumpEvent, i) in events.Select((e, i) => (e, i)))
                await ArriveAsync(120 + (10 * i), pumpEvent);
        }

        public async Task ArriveAsync(int arrived, string pumpEvent)
        {
            _clock.AdjustTime(new DateTimeOffset(T.AddMinutes(arrived)));
            var suspend = pumpEvent[0] == 'S';
            var mills = new DateTimeOffset(T.AddMinutes(int.Parse(pumpEvent[1..]))).ToUnixTimeMilliseconds();
            if (_source == Source.Treatments)
            {
                await _treatments.DecomposeBatchAsync(
                    [new Treatment { Id = pumpEvent, EventType = suspend ? "Pump Suspend" : "Pump Resume", Mills = mills }],
                    WriteOrigin.Live, default, new TreatmentDecomposition());
                return;
            }

            await _statuses.DecomposeBatchAsync(
                [
                    new DeviceStatus
                    {
                        Id = pumpEvent,
                        Mills = mills,
                        Device = "openaps://test",
                        Pump = new PumpStatus { Status = new PumpStatusDetails { Suspended = suspend } },
                    },
                ],
                null, WriteOrigin.Live);
        }

        /// <summary>Stores an open suspension as another writer does.</summary>
        public async Task StoreOtherSuspensionAsync(string id, int arrived, int start)
        {
            _clock.AdjustTime(new DateTimeOffset(T.AddMinutes(arrived)));
            await _spans.UpsertStateSpanAsync(new StateSpan
            {
                Category = StateSpanCategory.PumpMode,
                State = PumpModeState.Suspended.ToString(),
                StartTimestamp = T.AddMinutes(start),
                Source = "other",
                OriginalId = id,
            }, WriteOrigin.Live);
        }

        /// <summary>Ends the suspension <paramref name="id"/>, or the only one, as a person does.</summary>
        public async Task EndByHandAsync(string? id, int at)
        {
            var span = (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode))
                .Single(s => id is null || s.OriginalId == id);
            span.EndTimestamp = T.AddMinutes(at);
            (await _spans.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live)).Should().NotBeNull();
        }

        public async Task<IReadOnlyList<(int Start, int? End)>> SuspensionsAsync() =>
            [.. (await _spans.GetStateSpansAsync(category: StateSpanCategory.PumpMode, descending: false))
                .Select(s => (Minute(s.StartTimestamp), s.EndTimestamp is { } end ? Minute(end) : (int?)null))
                .Order()];

        private static int Minute(DateTime at) => (int)(at - T).TotalMinutes;
    }
}
