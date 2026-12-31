using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Twiist.Mappers;
using Nocturne.Connectors.Twiist.Models;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// Temp basals a source reports again once it knows what they were stored without, the scheduled rate they are
/// worked out from or the end of a suspension, and which rates are known when they are first stored, through
/// <see cref="Nocturne.API.Services.ConnectorPublishing.TreatmentPublisher"/> into SQLite.
/// </summary>
[Trait("Category", "Unit")]
public sealed class CompleteTempBasalsTests : IDisposable
{
    private const string Source = DataSources.TwiistConnector;

    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTreatmentStore _store = new();

    public void Dispose() => _store.Dispose();

    /// <summary>The five-minute interval <paramref name="slot"/> of a package whose scheduled rate is <paramref name="scheduled"/>.</summary>
    private static TempBasal Interval(int slot, double delta, double? scheduled) => new()
    {
        LegacyId = $"interval-{slot}",
        DataSource = Source,
        StartTimestamp = Noon.AddMinutes(5 * slot),
        EndTimestamp = Noon.AddMinutes(5 * (slot + 1)),
        Rate = scheduled is { } rate ? Math.Max(0, rate + delta) : null,
        ScheduledRate = scheduled,
        Origin = TempBasalOrigin.Algorithm,
    };

    private async Task SyncAsync(params TempBasal[] package)
    {
        (await _store.Publisher.CompleteTempBasalsAsync(package, Source, WriteOrigin.Live)).Should().BeTrue();
        (await _store.Publisher.PublishTempBasalsAsync(package, Source, WriteOrigin.Live, scheduleAsRead: true)).Should().BeTrue();
    }

    private Task<List<double?>> RatesAsync() =>
        _store.Context.TempBasals.AsNoTracking().OrderBy(t => t.Timestamp).Select(t => t.Rate).ToListAsync();

    [Fact]
    public async Task An_unknown_rate_is_filled_when_the_schedule_is_the_same_on_both_sides()
    {
        await SyncAsync(Interval(0, 0.5, 0.5));
        await SyncAsync(Interval(0, 0.5, null), Interval(1, 0.25, null), Interval(2, 0.5, null));
        (await RatesAsync()).Should().Equal(1.0, null, null);

        await SyncAsync(Interval(0, 0.5, 0.5), Interval(1, 0.25, 0.5), Interval(2, 0.5, 0.5), Interval(3, 0, 0.5));

        (await RatesAsync()).Should().Equal(1.0, 0.75, 1.0, 0.5);
        (await _store.Context.TempBasals.AsNoTracking().SingleAsync(t => t.LegacyId == "interval-1"))
            .ScheduledRate.Should().Be(0.5);
    }

    [Fact]
    public async Task An_unknown_rate_stays_unknown_when_the_schedule_changed_across_the_gap()
    {
        await SyncAsync(Interval(0, 0, 0.5));
        await SyncAsync(Interval(0, 0, null), Interval(1, 0, null));

        await SyncAsync(Interval(0, 0, 0.75), Interval(1, 0, 0.75), Interval(2, 0, 0.75));

        (await RatesAsync()).Should().Equal(0.5, null, 0.75);

        await SyncAsync(Interval(0, 0, 0.5), Interval(1, 0, 0.5), Interval(2, 0, 0.5), Interval(3, 0, 0.5));

        (await RatesAsync()).Should().Equal(new double?[] { 0.5, null, 0.75, 0.5 }, "the row stored after the gap ran under another schedule");
    }

    [Fact]
    public async Task An_unknown_rate_stays_unknown_when_no_known_schedule_comes_before_it()
    {
        await SyncAsync(Interval(0, 0, null));
        await SyncAsync(Interval(0, 0, 0.5), Interval(1, 0, 0.5));

        await SyncAsync(Interval(0, 0, 0.5), Interval(1, 0, 0.5));

        (await RatesAsync()).Should().Equal(null, 0.5);
    }

    [Fact]
    public async Task A_known_rate_is_replaced_neither_by_an_unknown_nor_by_another_known_one()
    {
        await SyncAsync(Interval(0, 0.5, 0.5));
        await SyncAsync(Interval(0, 0.5, 0.5), Interval(1, -0.5, 0.5));

        await SyncAsync(Interval(0, 0.5, null), Interval(1, -0.5, null));
        (await RatesAsync()).Should().Equal(1.0, 0.0);

        await SyncAsync(Interval(0, 0.5, 0.75), Interval(1, -0.5, 0.75));
        (await RatesAsync()).Should().Equal(1.0, 0.0);
    }

    [Fact]
    public async Task A_rate_filled_as_0_is_stored_as_0()
    {
        await SyncAsync(Interval(0, 0, 0.5));
        await SyncAsync(Interval(0, 0, null), Interval(1, -0.5, null));

        await SyncAsync(Interval(0, 0, 0.5), Interval(1, -0.5, 0.5));

        (await RatesAsync()).Should().Equal(0.5, 0.0);
    }

    [Fact]
    public async Task A_filled_row_is_announced_once_as_a_live_update_of_the_same_row()
    {
        await SyncAsync(Interval(0, 0, 0.5));
        await SyncAsync(Interval(0, 0, null), Interval(1, 0.25, null));
        var id = (await _store.Context.TempBasals.AsNoTracking().SingleAsync(t => t.LegacyId == "interval-1")).Id;
        var before = _store.Changes.Changes.Count;

        await SyncAsync(Interval(0, 0, 0.5), Interval(1, 0.25, 0.5));
        await SyncAsync(Interval(0, 0, 0.5), Interval(1, 0.25, 0.5));

        var announced = _store.Changes.Changes.Skip(before).Where(change => change.HasRecords).ToList();
        var change = announced.Should().ContainSingle().Subject;
        change.Origin.Should().Be(WriteOrigin.Live);
        change.Created.Should().BeEmpty();
        change.Deleted.Should().BeEmpty();
        change.Updated.Should().ContainSingle().Which.Should().BeOfType<TempBasal>()
            .Which.Should().Match<TempBasal>(t => t.Id == id && t.Rate == 0.75);
    }

    /// <summary>Nightscout can hold the span of a person's edit, and the next sync finds nothing left to complete.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_completion_wrote_is_sent_upstream_also_when_it_failed_after_its_commit(bool fails)
    {
        await SyncAsync(Interval(0, 0, 0.5));
        await SyncAsync(Interval(0, 0, null), Interval(1, 0.25, null));
        var id = (await _store.Context.TempBasals.AsNoTracking().SingleAsync(t => t.LegacyId == "interval-1")).Id;
        _store.SentToWriteBack.Clear();
        _store.Changes.Failure = fails ? () => new DbUpdateException("store down") : null;

        var completed = await _store.Publisher.CompleteTempBasalsAsync(
            [Interval(0, 0, 0.5), Interval(1, 0.25, 0.5)], Source, WriteOrigin.Live);

        completed.Should().Be(!fails);
        _store.SentToWriteBack.Should().ContainSingle().Which.Should().BeOfType<TempBasal>()
            .Which.Should().Match<TempBasal>(t => t.Id == id && t.Rate == 0.75);
    }

    [Theory]
    [InlineData("rate")]
    [InlineData("percent")]
    [InlineData("deleted")]
    [InlineData("suspended")]
    public async Task A_change_that_lands_between_the_read_and_the_write_stands(string change)
    {
        await SyncAsync(Interval(0, 0, null));
        var read = (await _store.TempBasals.GetByLegacyIdsAsync(["interval-0"])).Single();
        var row = _store.Context.TempBasals.Where(t => t.Id == read.Id);
        await (change switch
        {
            "rate" => row.ExecuteUpdateAsync(s => s.SetProperty(t => t.Rate, (double?)0.2)),
            "percent" => row.ExecuteUpdateAsync(s => s.SetProperty(t => t.Percent, (double?)-50)),
            "deleted" => row.ExecuteUpdateAsync(s => s.SetProperty(t => t.DeletedAt, (DateTime?)Noon.AddDays(1))),
            _ => row.ExecuteUpdateAsync(s => s.SetProperty(t => t.Origin, nameof(TempBasalOrigin.Suspended))),
        });

        read.Rate = 0.9;
        read.ScheduledRate = 0.5;
        var written = await _store.TempBasals.CompleteAsync([read], WriteOrigin.Live);

        written.Should().BeEmpty();
        (await _store.Context.TempBasals.IgnoreQueryFilters().AsNoTracking().SingleAsync())
            .Rate.Should().Be(change == "rate" ? (double?)0.2 : null);
    }

    [Fact]
    public async Task Another_sources_row_under_the_same_id_is_left_alone()
    {
        await SyncAsync(Interval(0, 0, 0.5), Interval(1, 0, null));
        await _store.Context.TempBasals.Where(t => t.LegacyId == "interval-1")
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.DataSource, DataSources.GlookoConnector));

        (await _store.Publisher.CompleteTempBasalsAsync(
            [Interval(0, 0, 0.5), Interval(1, 0, 0.5)], Source, WriteOrigin.Live)).Should().BeTrue();

        (await RatesAsync()).Should().Equal(0.5, null);
    }

    private static TempBasal[] Package(double scheduled, params int[] slots) =>
        [.. slots.Select(slot => Interval(slot, 0, scheduled))];

    [Fact]
    public async Task A_first_sync_knows_only_the_newest_interval_and_asks_no_stored_profile()
    {
        _store.WhileSettling = () => throw new InvalidOperationException("A stored profile is not what twiist measured from.");

        await SyncAsync(Package(0.5, 0, 1, 2));
        await SyncAsync(Package(0.5, 0, 1, 2, 3));

        (await RatesAsync()).Should().Equal(null, null, 0.5, 0.5);
        (await _store.Context.TempBasals.AsNoTracking().OrderBy(t => t.Timestamp).Select(t => t.ScheduledRate).ToListAsync())
            .Should().Equal(null, null, 0.5, 0.5);
    }

    [Fact]
    public async Task Intervals_of_a_gap_the_schedule_changed_in_are_unknown_and_stay_so_when_it_changes_back()
    {
        await SyncAsync(Package(0.5, 0));

        await SyncAsync(Package(0.75, 0, 1, 2, 3));
        (await RatesAsync()).Should().Equal(0.5, null, null, 0.75);

        await SyncAsync(Package(0.5, 0, 1, 2, 3, 4));
        (await RatesAsync()).Should().Equal(0.5, null, null, 0.75, 0.5);
    }

    [Fact]
    public async Task Intervals_of_a_gap_with_the_same_schedule_on_both_sides_are_stored_known_at_once()
    {
        await SyncAsync(Interval(0, 0, 0.5));
        var before = _store.Changes.Changes.Count;

        await SyncAsync(Interval(0, 0, 0.5), Interval(1, 0.25, 0.5), Interval(2, -0.5, 0.5), Interval(3, 0, 0.5));

        (await RatesAsync()).Should().Equal(0.5, 0.75, 0.0, 0.5);
        var change = _store.Changes.Changes.Skip(before).Where(c => c.HasRecords).Should().ContainSingle().Subject;
        change.Created.Should().HaveCount(3);
        change.Updated.Should().BeEmpty();
    }

    [Fact]
    public async Task An_interval_first_read_before_a_stored_one_of_another_schedule_is_unknown()
    {
        await SyncAsync(Package(0.5, 0));
        await SyncAsync(Package(0.75, 0, 3));

        await SyncAsync(Package(0.5, 0, 1, 2, 3, 4));

        (await RatesAsync()).Should().Equal(0.5, null, null, 0.75, 0.5);
    }

    [Fact]
    public async Task After_a_gap_longer_than_the_package_only_the_newest_interval_is_known()
    {
        await SyncAsync(Package(0.5, 0));

        await SyncAsync(Package(0.5, 60, 61, 62));

        (await RatesAsync()).Should().Equal(0.5, null, null, 0.5);
    }

    [Fact]
    public async Task The_order_of_the_package_and_of_the_stored_rows_decides_nothing()
    {
        await SyncAsync(Package(0.75, 10));
        await SyncAsync(Package(0.5, 9));

        await SyncAsync(Package(0.75, 12, 10, 11, 9));

        (await RatesAsync()).Should().Equal(0.5, 0.75, 0.75, 0.75);
    }

    [Fact]
    public async Task A_newest_interval_the_package_holds_twice_keeps_its_rate()
    {
        await SyncAsync(Package(0.5, 0, 1, 1));

        (await RatesAsync()).Should().Equal(null, 0.5);
    }

    [Fact]
    public async Task With_one_new_interval_in_each_package_every_rate_is_known_across_a_schedule_change()
    {
        double ScheduleAt(int slot) => slot < 6 ? 0.5 : 0.75;

        for (var newest = 0; newest < 12; newest++)
            await SyncAsync(Package(ScheduleAt(newest), [.. Enumerable.Range(0, newest + 1).TakeLast(4)]));

        (await RatesAsync()).Should().Equal(Enumerable.Range(0, 12).Select(slot => (double?)ScheduleAt(slot)));
    }

    [Fact]
    public async Task A_suspension_after_the_newest_interval_does_not_make_it_unknown()
    {
        await SyncTwiistAsync(Intervals(0), Dose("Suspend", 6));

        (await RatesAsync()).Should().Equal(0.5, 0.0);
    }

    [Fact]
    public async Task A_source_that_reports_the_schedule_of_each_span_keeps_every_rate()
    {
        (await _store.Publisher.PublishTempBasalsAsync(
            [Interval(0, 0, 0.5), Interval(1, 0, 0.75)], Source, WriteOrigin.Live)).Should().BeTrue();

        (await RatesAsync()).Should().Equal(0.5, 0.75);
    }

    private static TwiistInsulinDose Dose(string type, double minute) =>
        new() { DoseType = type, StartDate = Noon.AddMinutes(minute), Value = 1m };

    /// <summary>A sync as the twiist connector makes it, of <paramref name="intervals"/> and an insulin history.</summary>
    private async Task SyncTwiistAsync(TempBasal[] intervals, params TwiistInsulinDose[] history)
    {
        var mapper = new TwiistTempBasalMapper(NullLogger.Instance);
        List<TwiistInsulinDose> doses = [.. history];
        List<TempBasal> package = [.. intervals, .. mapper.MapSuspensions(doses)];
        foreach (var span in package)
            span.DataSource = Source;

        (await _store.Publisher.CompleteTempBasalsAsync(
            package, Source, WriteOrigin.Live, resumedAt: mapper.LoneResume(doses))).Should().BeTrue();
        (await _store.Publisher.PublishTempBasalsAsync(
            package, Source, WriteOrigin.Live, positionOf: mapper.PositionReader(doses), scheduleAsRead: true)).Should().BeTrue();
    }

    private static TempBasal[] Intervals(params int[] slots) => Package(0.5, slots);

    private Task<List<DateTime?>> SuspensionEndsAsync() =>
        _store.Context.TempBasals.AsNoTracking()
            .Where(t => t.Origin == nameof(TempBasalOrigin.Suspended))
            .OrderBy(t => t.Timestamp).Select(t => t.EndTimestamp).ToListAsync();

    [Fact]
    public async Task A_suspension_stored_open_takes_the_end_a_later_package_gives_it_as_one_live_update()
    {
        await SyncTwiistAsync([], Dose("Suspend", 6));
        (await SuspensionEndsAsync()).Should().Equal((DateTime?)null);
        var id = (await _store.Context.TempBasals.AsNoTracking().SingleAsync()).Id;
        var before = _store.Changes.Changes.Count;

        await SyncTwiistAsync([], Dose("Suspend", 6), Dose("Resume", 22));
        await SyncTwiistAsync([], Dose("Suspend", 6), Dose("Resume", 22));

        (await SuspensionEndsAsync()).Should().Equal(Noon.AddMinutes(22));
        var change = _store.Changes.Changes.Skip(before).Where(c => c.HasRecords).Should().ContainSingle().Subject;
        change.Origin.Should().Be(WriteOrigin.Live);
        change.Created.Should().BeEmpty();
        change.Deleted.Should().BeEmpty();
        change.Updated.Should().ContainSingle().Which.Should().BeOfType<TempBasal>()
            .Which.Should().Match<TempBasal>(t => t.Id == id && t.EndTimestamp == Noon.AddMinutes(22) && t.Rate == 0);
    }

    [Fact]
    public async Task An_end_that_is_stored_is_replaced_neither_by_none_nor_by_another_one()
    {
        await SyncTwiistAsync([], Dose("Suspend", 6), Dose("Resume", 22));

        await SyncTwiistAsync([], Dose("Suspend", 6));
        (await SuspensionEndsAsync()).Should().Equal(Noon.AddMinutes(22));

        await SyncTwiistAsync([], Dose("Suspend", 6), Dose("Resume", 40));
        (await SuspensionEndsAsync()).Should().Equal(Noon.AddMinutes(22));
    }

    [Fact]
    public async Task A_rate_and_an_end_are_both_filled_from_one_package()
    {
        await SyncTwiistAsync(Intervals(0));
        await SyncTwiistAsync([Interval(0, 0, null), Interval(1, 0.25, null)], Dose("Suspend", 11));

        await SyncTwiistAsync([Interval(0, 0, 0.5), Interval(1, 0.25, 0.5)], Dose("Suspend", 11), Dose("Resume", 22));

        (await RatesAsync()).Should().Equal(0.5, 0.75, 0.0);
        (await SuspensionEndsAsync()).Should().Equal(Noon.AddMinutes(22));
    }

    [Fact]
    public async Task An_end_before_the_start_is_not_written()
    {
        TempBasal Suspension(DateTime? end) => new()
        {
            LegacyId = "suspension",
            DataSource = Source,
            StartTimestamp = Noon,
            EndTimestamp = end,
            Rate = 0,
            Origin = TempBasalOrigin.Suspended,
        };
        await SyncAsync(Suspension(null));

        await SyncAsync(Suspension(Noon.AddMinutes(-1)));

        (await SuspensionEndsAsync()).Should().Equal((DateTime?)null);
    }

    [Fact]
    public async Task An_open_temp_basal_that_is_not_a_suspension_takes_no_end()
    {
        var open = Interval(0, 0, 0.5);
        open.EndTimestamp = null;
        await SyncAsync(open);

        await SyncAsync(Interval(0, 0, 0.5));

        (await _store.Context.TempBasals.AsNoTracking().SingleAsync()).EndTimestamp.Should().BeNull();
    }

    [Theory]
    [InlineData("end")]
    [InlineData("deleted")]
    [InlineData("origin")]
    [InlineData("start")]
    public async Task A_change_that_lands_before_the_end_is_written_stands(string change)
    {
        await SyncTwiistAsync([], Dose("Suspend", 6));
        var read = (await _store.TempBasals.GetNewestFromSourceAsync(Source, Noon))!;
        var row = _store.Context.TempBasals.Where(t => t.Id == read.Id);
        await (change switch
        {
            "end" => row.ExecuteUpdateAsync(s => s.SetProperty(t => t.EndTimestamp, (DateTime?)Noon.AddMinutes(9))),
            "deleted" => row.ExecuteUpdateAsync(s => s.SetProperty(t => t.DeletedAt, (DateTime?)Noon.AddDays(1))),
            "origin" => row.ExecuteUpdateAsync(s => s.SetProperty(t => t.Origin, nameof(TempBasalOrigin.Manual))),
            _ => row.ExecuteUpdateAsync(s => s.SetProperty(t => t.Timestamp, Noon.AddMinutes(30))),
        });

        read.EndTimestamp = Noon.AddMinutes(22);
        var written = await _store.TempBasals.CompleteAsync([read], WriteOrigin.Live);

        written.Should().BeEmpty();
        (await _store.Context.TempBasals.IgnoreQueryFilters().AsNoTracking().SingleAsync())
            .EndTimestamp.Should().Be(change == "end" ? (DateTime?)Noon.AddMinutes(9) : null);
    }

    [Fact]
    public async Task A_resume_whose_suspend_has_left_the_history_ends_the_open_suspension_that_is_the_newest_record()
    {
        await SyncTwiistAsync(Intervals(0, 1), Dose("Suspend", 6));

        await SyncTwiistAsync(Intervals(0, 1, 5), Dose("Resume", 22));
        await SyncTwiistAsync(Intervals(0, 1, 5, 6), Dose("Resume", 22));

        (await SuspensionEndsAsync()).Should().Equal(
            new DateTime?[] { Noon.AddMinutes(22) }, "it also stays, although its start is among the intervals read");
    }

    [Theory]
    [InlineData("a newer record", 22)]
    [InlineData("a day has passed", 6 + 24 * 60 + 1)]
    [InlineData("it started later", 3)]
    public async Task A_resume_without_a_suspend_leaves_the_suspension_open_when(string reason, double resumed)
    {
        await SyncTwiistAsync(reason == "a newer record" ? Intervals(0, 2) : Intervals(0), Dose("Suspend", 6));

        await SyncTwiistAsync(Intervals(0), Dose("Resume", resumed));

        (await SuspensionEndsAsync()).Should().Equal(new DateTime?[] { null }, reason);
    }

    [Theory]
    [InlineData(0.5, false)]
    [InlineData(null, false)]
    [InlineData(0.0, true)]
    public async Task A_resume_without_a_suspend_ends_a_suspension_only_when_the_package_delivers_nothing_between(
        double? rate, bool ends)
    {
        await SyncTwiistAsync(Intervals(0, 1), Dose("Suspend", 6));

        var between = Interval(3, 0, 0.5);
        between.Rate = rate;
        await SyncTwiistAsync([.. Intervals(0, 1), between, .. Intervals(7)], Dose("Resume", 37));

        (await SuspensionEndsAsync()).Should().Equal(ends ? Noon.AddMinutes(37) : (DateTime?)null);
    }

    /// <summary>
    /// The interval at slot 3 ran 0.5 below a schedule. When that schedule is 0.5 then and now it delivered nothing. When it
    /// was 0.75, the schedule of now makes the 0.25 it delivered read as 0.
    /// </summary>
    [Theory]
    [InlineData(0.5, true)]
    [InlineData(0.75, false)]
    public async Task A_resume_ends_a_suspension_past_a_rate_of_zero_only_when_the_schedule_is_known(double before, bool ends)
    {
        await SyncTwiistAsync(Package(before, 0, 1), Dose("Suspend", 6));

        await SyncTwiistAsync([.. Package(0.5, 0, 1), Interval(3, -0.5, 0.5), .. Package(0.5, 7)], Dose("Resume", 37));

        (await SuspensionEndsAsync()).Should().Equal(ends ? Noon.AddMinutes(37) : (DateTime?)null);
    }

    [Fact]
    public async Task A_resume_leaves_the_suspension_open_past_a_rate_of_zero_when_no_stored_interval_tells_the_schedule()
    {
        await SyncTwiistAsync([], Dose("Suspend", 6));

        await SyncTwiistAsync([Interval(3, -0.5, 0.5), .. Package(0.5, 7)], Dose("Resume", 37));

        (await SuspensionEndsAsync()).Should().Equal((DateTime?)null);
    }

    [Fact]
    public async Task A_resume_without_a_suspend_leaves_another_sources_suspension_open()
    {
        await SyncTwiistAsync([], Dose("Suspend", 6));
        await _store.Context.TempBasals.ExecuteUpdateAsync(s => s.SetProperty(t => t.DataSource, DataSources.GlookoConnector));

        await SyncTwiistAsync(Intervals(5), Dose("Resume", 22));

        (await SuspensionEndsAsync()).Should().Equal((DateTime?)null);
    }

    [Fact]
    public async Task An_open_suspension_older_than_the_history_is_kept_among_the_intervals_read()
    {
        await SyncTwiistAsync(Intervals(0, 1), Dose("Suspend", 6));

        await SyncTwiistAsync(Intervals(0, 1, 5));
        (await SuspensionEndsAsync()).Should().Equal(new DateTime?[] { null }, "an empty history says nothing of it");

        await SyncTwiistAsync(Intervals(0, 1, 5), Dose("Bolus", 20));
        (await SuspensionEndsAsync()).Should().Equal(new DateTime?[] { null }, "the history begins after it");
    }

    [Fact]
    public async Task A_suspension_the_history_reaches_past_and_no_longer_holds_is_deleted()
    {
        await SyncTwiistAsync(Intervals(0, 1), Dose("Suspend", 6));

        await SyncTwiistAsync(Intervals(0, 1, 5), Dose("Bolus", 2));

        (await SuspensionEndsAsync()).Should().BeEmpty();
    }

    private static TempBasal[] KeyedIntervals(params int[] slots) =>
        [.. Intervals(slots).Select(interval =>
        {
            interval.LegacyId = $"twiist_tempbasal_{interval.StartTimestamp.Ticks}";
            return interval;
        })];

    private async Task<int[]> StoredSlotsAsync() =>
        [.. (await StoredAsync())
            .Where(t => t.Origin == TempBasalOrigin.Algorithm)
            .Select(t => (int)(t.StartTimestamp - Noon).TotalMinutes / 5).Order()];

    [Theory]
    [InlineData(new int[0])]
    [InlineData(new[] { 6, 7 })]
    public async Task An_interval_older_than_the_delivery_blob_is_kept_when_the_history_reaches_further_back(int[] slots)
    {
        TwiistInsulinDose[] history = [Dose("Suspend", 1), Dose("Resume", 2), Dose("Suspend", 38)];
        await SyncTwiistAsync(KeyedIntervals(0, 1, 2, 3, 6, 7), history);

        await SyncTwiistAsync(KeyedIntervals(slots), history);

        (await StoredSlotsAsync()).Should().Equal(0, 1, 2, 3, 6, 7);
    }

    [Fact]
    public async Task An_interval_the_delivery_blob_reaches_past_and_no_longer_holds_is_deleted()
    {
        await SyncTwiistAsync(KeyedIntervals(0, 1, 2, 3));

        await SyncTwiistAsync(KeyedIntervals(1, 3));

        (await StoredSlotsAsync()).Should().Equal(0, 1, 3);
    }

    [Fact]
    public async Task Insulin_on_board_withholds_basal_only_to_the_end_that_was_written()
    {
        var now = Noon.AddMinutes(60).ToMills();
        await SyncTwiistAsync([], Dose("Suspend", 0));
        var open = await BasalIobAsync(await StoredAsync(), now);

        await SyncTwiistAsync([], Dose("Suspend", 0), Dose("Resume", 20));
        var closed = await BasalIobAsync(await StoredAsync(), now);

        var twentyMinutes = await BasalIobAsync(
            [new TempBasal { StartTimestamp = Noon, EndTimestamp = Noon.AddMinutes(20), Rate = 0, Origin = TempBasalOrigin.Suspended }], now);
        closed.Should().BeNegative().And.Be(twentyMinutes);
        open.Should().BeLessThan(closed!.Value, "while it is open the whole hour counts as suspended");
    }

    private async Task<List<TempBasal>> StoredAsync() =>
        [.. await _store.TempBasals.GetAsync(null, null, null, Source)];

    private static async Task<double?> BasalIobAsync(List<TempBasal> tempBasals, long at)
    {
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(4.0);
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity.Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(50.0);
        var calculator = new IobCalculator(
            therapy.Object, sensitivity.Object, MockBasalSegments.Flat(1.0).Object,
            Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(), MockStateSpans.Empty().Object);

        return (await calculator.CalculateFromTreatmentsAsync([], tempBasals, PumpSuspensions.None, at)).BasalIob;
    }
}
