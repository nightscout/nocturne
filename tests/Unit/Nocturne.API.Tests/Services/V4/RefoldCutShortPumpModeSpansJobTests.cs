using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The window the job rebuilds, the uploads it folds the window's records in, and where each run resets,
/// pages and resumes, with the store and the folds faked.
/// </summary>
[Trait("Category", "Unit")]
public class RefoldCutShortPumpModeSpansJobTests
{
    private static readonly TenantContext Tenant = new(Guid.CreateVersion7(), "t", "T", true, IsDemo: false);
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = Now.AddHours(-6).AddSeconds(30);
    private static readonly DateTime From = Now.AddHours(-6).AddMinutes(-10);
    private static readonly int FromMinute = (int)((From - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMinute);

    private readonly Mock<IStateSpanRepository> _store = new();
    private readonly Mock<IDeviceStatusService> _statuses = new();
    private readonly Mock<ITreatmentService> _treatments = new();
    private readonly List<string> _calls = [];
    private readonly Dictionary<Guid, string> _names = [];

    public RefoldCutShortPumpModeSpansJobTests()
    {
        _store.Setup(s => s.ResetPumpSuspensionsAsync(It.IsAny<DateTime>(), PumpFoldSpans.Suspensions, It.IsAny<CancellationToken>()))
            .Callback((DateTime from, PumpFoldSpans _, CancellationToken _) => _calls.Add($"reset {from:HH:mm}"))
            .ReturnsAsync(0);
        _store.Setup(s => s.CarryPumpSuspensionsAsync(It.IsAny<IReadOnlyDictionary<string, DateTime>>(), PumpFoldSpans.Suspensions, It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyDictionary<string, DateTime> opened, PumpFoldSpans _, CancellationToken _) =>
                _calls.Add($"carry {string.Join(",", opened.Keys)}"))
            .ReturnsAsync(0);
        _store.Setup(s => s.KeepPumpSuspensionEndsAsync(It.IsAny<DateTime>(), PumpFoldSpans.Suspensions, It.IsAny<CancellationToken>()))
            .Callback((DateTime from, PumpFoldSpans _, CancellationToken _) => _calls.Add($"ends {from:HH:mm}"))
            .ReturnsAsync(0);
        _store.Setup(s => s.GetPumpSuspensionWindowStartAsync(It.IsAny<DateTime>(), PumpFoldSpans.Suspensions, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, PumpFoldSpans _, CancellationToken _) => from);
        _statuses.Setup(d => d.PumpSuspensionWindowStartAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime _, CancellationToken _) => from);
        _statuses.Setup(d => d.ReplayPumpModesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => Replayed("statuses", ids));
        _treatments.Setup(d => d.ReplayPumpSuspensionsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => Replayed("treatments", ids));
        Inputs();
    }

    [Fact]
    public async Task With_no_cut_short_span_the_job_is_done_and_writes_nothing()
    {
        (await RunAsync(cursor: null)).Should().Be(JobOutcome.Done);

        _calls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_first_run_finds_the_window_and_holds_its_start_to_the_minute()
    {
        CutShortAt(Start);
        _statuses.Setup(d => d.PumpSuspensionWindowStartAsync(It.IsAny<DateTime>(), DateTime.MaxValue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime _, CancellationToken _) => from < From.AddMinutes(5) ? from : From.AddMinutes(5));

        var outcome = await RunAsync(cursor: null);

        outcome.Should().Be(JobOutcome.Resume(new JobCursor(Page: FromMinute + 5), Now));
        _calls.Should().BeEmpty("the window is reset by the next run, from the cursor a retry keeps");
    }

    /// <summary>
    /// A span that reaches into the window moves its start back, and the records that opened the spans
    /// from there move it again, until neither does.
    /// </summary>
    [Fact]
    public async Task The_window_start_moves_back_until_no_span_reaches_into_it()
    {
        CutShortAt(Start);
        var straddler = From.AddMinutes(-60);
        _store.Setup(s => s.GetPumpSuspensionWindowStartAsync(It.IsAny<DateTime>(), PumpFoldSpans.Suspensions, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, PumpFoldSpans _, CancellationToken _) => from > straddler ? straddler : from);
        _statuses.Setup(d => d.PumpSuspensionWindowStartAsync(It.IsAny<DateTime>(), DateTime.MaxValue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime _, CancellationToken _) => from == straddler ? From.AddMinutes(-75) : from);

        var outcome = await RunAsync(cursor: null);

        outcome.Should().Be(JobOutcome.Resume(new JobCursor(Page: FromMinute - 75), Now));
    }

    [Fact]
    public async Task A_window_with_records_is_reset_in_a_run_of_its_own()
    {
        Inputs(Status("s1", arrived: 1), Treatment("t1", arrived: 2));

        (await RunAsync(Window())).Should().Be(JobOutcome.Resume(Reset, Now));

        _calls.Should().Equal($"reset {From:HH:mm}");
    }

    [Fact]
    public async Task The_window_is_folded_in_the_uploads_the_server_stored_its_records_in()
    {
        Inputs(
            Status("s1", arrived: 1), Treatment("t1", arrived: 2), Status("s3", arrived: 4), Status("s2", arrived: 3),
            Status("s2b", arrived: 3, dated: 1));

        (await RunAsync(Reset)).Should().Be(JobOutcome.Done);

        _calls.Should().Equal(
            "statuses s1", "carry opened-s1",
            "treatments t1", "carry opened-t1",
            "statuses s2,s2b", "carry opened-s2",
            "statuses s3", "carry opened-s3",
            $"ends {From:HH:mm}");
    }

    [Fact]
    public async Task A_full_page_resumes_after_the_last_upload_it_folded_and_the_next_run_folds_on()
    {
        Inputs(Status("s1", arrived: 1), Status("s2", arrived: 2), Treatment("t1", arrived: 3));

        var first = await RunAsync(Reset, inputsPerRun: 2);
        first.Should().Be(JobOutcome.Resume(Window(storedThrough: 2), Now));
        var second = await RunAsync(((JobOutcome.Resumed)first).Cursor, inputsPerRun: 2);

        second.Should().Be(JobOutcome.Done);
        _calls.Where(c => !c.StartsWith("carry", StringComparison.Ordinal)).Should().Equal(
            "statuses s1", "statuses s2", "treatments t1", $"ends {From:HH:mm}");
    }

    /// <summary>
    /// A page ends with the whole upload its last record arrived in, and leaves the records stored after
    /// that upload to the next run.
    /// </summary>
    [Fact]
    public async Task A_page_ends_at_an_upload_never_inside_one()
    {
        Inputs(Status("s1", arrived: 1), Status("s2", arrived: 2), Status("s3", arrived: 2, dated: 1), Treatment("t1", arrived: 3));

        var first = await RunAsync(Reset, inputsPerRun: 2);

        first.Should().Be(JobOutcome.Resume(Window(storedThrough: 2), Now));
        _calls.Where(c => !c.StartsWith("carry", StringComparison.Ordinal)).Should().Equal("statuses s1", "statuses s2,s3");
    }

    /// <summary>
    /// A retried run carries every upload by the keys of the spans its records can open, as the run that
    /// failed may have folded one and not carried it.
    /// </summary>
    [Fact]
    public async Task A_retried_run_carries_every_upload_by_its_records()
    {
        var s1 = Status("s1", arrived: 1);
        var t1 = Treatment("t1", arrived: 2);
        Inputs(s1, t1);

        (await RunAsync(Reset, attempts: 1)).Should().Be(JobOutcome.Done);

        _calls.Should().Equal(
            "statuses s1", $"carry {PumpSuspensionSpanKeys.OfStatus(s1.Record.Id)}",
            "treatments t1", $"carry {PumpSuspensionSpanKeys.OfTreatment("t1")}",
            $"ends {From:HH:mm}");
    }

    [Fact]
    public async Task A_window_with_no_records_is_done_without_a_reset()
    {
        (await RunAsync(Window())).Should().Be(JobOutcome.Done);

        _calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_after_the_last_full_page_that_finds_nothing_more_keeps_the_ends()
    {
        Inputs(Status("s1", arrived: 1));

        (await RunAsync(Window(storedThrough: 1))).Should().Be(JobOutcome.Done);

        _calls.Should().Equal($"ends {From:HH:mm}");
    }

    private void CutShortAt(DateTime start) =>
        _store.Setup(s => s.GetFirstCutShortPumpSuspensionAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CutShortPumpModeSpan(Guid.CreateVersion7(), start, Guid.CreateVersion7()));

    private IReadOnlyDictionary<string, DateTime> Replayed(string fold, IReadOnlyCollection<Guid> ids)
    {
        _calls.Add($"{fold} {string.Join(",", ids.Select(id => _names[id]))}");
        return new Dictionary<string, DateTime> { [$"opened-{_names[ids.First()]}"] = Now };
    }

    private static JobCursor Window(int? storedThrough = null) => new(
        At: storedThrough is { } at ? new DateTimeOffset(Arrived(at), TimeSpan.Zero) : null,
        Page: FromMinute);

    private static JobCursor Reset => new(At: RefoldCutShortPumpModeSpansJob.ResetDone, Page: FromMinute);

    private static DateTime Arrived(int minutes) => Start.AddMinutes(minutes);

    private (StoredArrival Record, bool Status) Status(string name, int arrived, int dated = 0) =>
        (Record(name, arrived, dated), true);

    private (StoredArrival Record, bool Status) Treatment(string name, int arrived) => (Record(name, arrived, 0), false);

    private StoredArrival Record(string name, int arrived, int dated)
    {
        var id = Guid.CreateVersion7();
        _names[id] = name;
        return new StoredArrival(id, Arrived(arrived), Start.AddMinutes(dated), name);
    }

    /// <summary>Each fold's records, paged as the repositories page them.</summary>
    private void Inputs(params (StoredArrival Record, bool Status)[] records)
    {
        _statuses.Setup(d => d.GetPumpSuspensionInputsAsync(From, It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime _, DateTime? after, int count, CancellationToken _) =>
                Page(records.Where(r => r.Status).Select(r => r.Record), after, count));
        _treatments.Setup(d => d.GetPumpSuspensionInputsAsync(From, It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime _, DateTime? after, int count, CancellationToken _) =>
                Page(records.Where(r => !r.Status).Select(r => r.Record), after, count));
    }

    private static IReadOnlyList<StoredArrival> Page(IEnumerable<StoredArrival> records, DateTime? after, int count)
    {
        var ordered = records.Where(r => after is null || r.ArrivedAt > after)
            .OrderBy(r => r.ArrivedAt).ThenBy(r => r.At).ThenBy(r => r.Id).ToList();
        if (ordered.Count <= count)
            return ordered;
        var last = ordered[count - 1].ArrivedAt;
        return [.. ordered.Where(r => r.ArrivedAt <= last)];
    }

    private async Task<JobOutcome> RunAsync(
        JobCursor? cursor, int inputsPerRun = RefoldCutShortPumpModeSpansJob.InputsPerRun, int attempts = 0)
    {
        await using var provider = new ServiceCollection()
            .AddSingleton(_store.Object)
            .AddSingleton(_statuses.Object)
            .AddSingleton(_treatments.Object)
            .BuildServiceProvider();
        return await new RefoldCutShortPumpModeSpansJob(NullLogger<RefoldCutShortPumpModeSpansJob>.Instance, inputsPerRun)
            .RunAsync(new JobRun(Tenant, cursor, attempts, provider, new DateTimeOffset(Now)), CancellationToken.None);
    }
}
