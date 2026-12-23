using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// Temp basals a source reports again once it knows the scheduled rate they are worked out from, through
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
        (await _store.Publisher.PublishTempBasalsAsync(package, Source, WriteOrigin.Live)).Should().BeTrue();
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

        written.Should().Be(0);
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
}
