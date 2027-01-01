using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Connectors.MyLife.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Services;

/// <summary>
/// What a <see cref="SyncRequest"/>'s window means to the MyLife connector. MyLife streams the
/// source a calendar month at a time and filters each month by a per-family bound, so both the
/// fetched window and the family bounds have to answer the request.
/// </summary>
public class MyLifeConnectorServiceSyncWindowTests
{
    private static readonly DateTime GlucoseWatermark = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime TreatmentWatermark = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Overlap the shared catch-up calculation subtracts to absorb clock drift.</summary>
    private static readonly TimeSpan CatchUpOverlap = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A background cycle carries the glucose watermark as its <c>from</c>. Treatments that fell
    /// behind — one cycle's publish failed while glucose succeeded — sit below that bound, and
    /// answering the run from it strands them there: every later cycle carries an even newer
    /// glucose watermark, so the gap is never crawled again.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenTreatmentsFellBehindGlucose_ResumesFromTheTreatmentWatermark()
    {
        var strandedBolus = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(BolusAt(strandedBolus)) { SwitchedOn = [SyncDataType.Glucose, SyncDataType.Boluses] };

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = GlucoseWatermark,
            To = null,
            DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses],
        });

        result.Success.Should().BeTrue();
        fixture.Sync.Since.Should().Be(TreatmentWatermark - CatchUpOverlap,
            "the month stream has to reach back to the family that fell behind");
        fixture.Boluses.Should().ContainSingle().Which.Timestamp.Should().Be(strandedBolus,
            "a treatment below the glucose bound is exactly the record the run owes the tenant");
    }

    /// <summary>
    /// A caller's lower bound is never narrowed by a family's resume point: an explicit <c>from</c>
    /// with no <c>to</c> is the shape an admin repairing a months-old gap sends, and answering it
    /// from the watermark fetches nothing and reports the run as a success with a zero count.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenGivenALowerBoundBelowTheResumePoint_HonoursTheCallersBound()
    {
        var askedFrom = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var repairedBolus = new DateTime(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(BolusAt(repairedBolus));

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = askedFrom,
            To = null,
            DataTypes = [SyncDataType.Boluses],
        });

        result.Success.Should().BeTrue();
        fixture.Sync.Since.Should().Be(askedFrom, "the caller asked for this lower bound");
        fixture.Boluses.Should().ContainSingle().Which.Timestamp.Should().Be(repairedBolus);
    }

    /// <summary>
    /// What a range stores moves the resume point, so one that starts above it reads the days between as well:
    /// no later run would ask for them.
    /// </summary>
    [Theory]
    [InlineData("2026-06-20")]
    [InlineData(null)]
    public async Task SyncDataAsync_WhenARangeStartsAboveTheResumePoint_StoresTheDaysBetweenToo(string? to)
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        DateTime? until = to is null ? null : DateTime.SpecifyKind(DateTime.Parse(to, CultureInfo.InvariantCulture), DateTimeKind.Utc);
        var fixture = new Fixture(BolusAt(TreatmentWatermark.AddDays(-1)), BolusAt(at));

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc),
            To = until,
            DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses],
        });

        fixture.Sync.Since.Should().BeBefore(TreatmentWatermark).And.BeOnOrAfter(TreatmentWatermark.AddDays(-2));
        fixture.Boluses.Select(b => b.Timestamp).Should().Equal(at);
        result.HistoryToCome.Should().BeNull("this run read it");
    }

    /// <summary>A range of one family leaves the point of the other where it is, so it reads nothing for it.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenARangeNamesGlucoseAlone_ReadsFromTheGlucosePoint()
    {
        var fixture = new Fixture(BolusAt(GlucoseWatermark.AddDays(5)));

        await fixture.RunAsync(new SyncRequest
        {
            From = new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc),
            To = new DateTime(2026, 6, 20, 0, 0, 0, DateTimeKind.Utc),
            DataTypes = [SyncDataType.Glucose],
        });

        fixture.Sync.Since.Should().Be(GlucoseWatermark - CatchUpOverlap);
        fixture.Boluses.Should().BeEmpty();
    }

    /// <summary>
    /// The treatment types share one resume point, so a run of some of them stores the others from that point on,
    /// and from nowhere before it.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenARunNamesSomeTreatmentTypes_StoresTheOthersFromTheResumePointOn()
    {
        var before = TreatmentWatermark.AddDays(-10);
        var after = TreatmentWatermark.AddDays(10);
        var fixture = new Fixture(
            BolusAt(before), TempBasalAt(before.AddHours(3)), BolusAt(after), TempBasalAt(after.AddHours(3)));

        await fixture.RunAsync(new SyncRequest { From = before.AddDays(-1), DataTypes = [SyncDataType.Boluses] });

        fixture.Boluses.Select(b => b.Timestamp).Should().Equal(before, after);
        fixture.TempBasals.Select(b => b.StartTimestamp).Should().Equal(after.AddHours(3));
    }

    /// <summary>A range that ends below the resume point moves nothing, so it stores what was asked for alone.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenARangeOfOneTypeEndsBelowTheResumePoint_StoresThatTypeAlone()
    {
        var before = TreatmentWatermark.AddDays(-10);
        var fixture = new Fixture(BolusAt(before), TempBasalAt(before.AddHours(3)));

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = before.AddDays(-1),
            To = before.AddDays(1),
            DataTypes = [SyncDataType.Boluses],
        });

        result.ItemsSynced.Keys.Should().Equal(SyncDataType.Boluses);
        fixture.TempBasals.Should().BeEmpty();
    }

    /// <summary>A type that is switched off stays off.</summary>
    [Fact]
    public async Task SyncDataAsync_WhenARunNamesSomeTreatmentTypes_StoresNoTypeThatIsSwitchedOff()
    {
        var at = TreatmentWatermark.AddDays(10);
        var fixture = new Fixture(BolusAt(at), TempBasalAt(at.AddHours(3))) { SwitchedOn = [SyncDataType.Boluses, SyncDataType.Notes] };

        var result = await fixture.RunAsync(new SyncRequest { From = at.AddDays(-1), DataTypes = [SyncDataType.Boluses] });

        result.ItemsSynced.Keys.Should().BeEquivalentTo([SyncDataType.Boluses, SyncDataType.Notes]);
        fixture.TempBasals.Should().BeEmpty();
    }

    /// <summary>
    /// A caller supplying no lower bound is not asking for everything: the tenant's own sync button
    /// sends that shape, and each family still stands on its own resume point.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheCallerSuppliesNoLowerBound_ResumesFromTheEarliestWatermark()
    {
        var fixture = new Fixture { SwitchedOn = [SyncDataType.Glucose, SyncDataType.Boluses] };

        await fixture.RunAsync(new SyncRequest
        {
            From = null,
            To = null,
            DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses],
        });

        fixture.Sync.Since.Should().Be(TreatmentWatermark - CatchUpOverlap);
    }

    /// <summary>
    /// A range naming no lower bound is the reset-cursor shape, and it asks for everything the
    /// source still holds — which for MyLife is its initial-sync floor. Answering it from the
    /// resume point resets nothing: the resume point is what it is asking to reset.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenAnExplicitRangeNamesNoLowerBound_CrawlsFromTheHistoryFloor()
    {
        // Both watermarks sit well inside the floor, so resuming from either is a different answer.
        var fixture = new Fixture(
            glucoseWatermark: DateTime.UtcNow.AddDays(-3),
            treatmentWatermark: DateTime.UtcNow.AddDays(-5));

        await fixture.RunAsync(new SyncRequest
        {
            From = null,
            To = DateTime.UtcNow,
            DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses],
        });

        fixture.Sync.Since.Should().BeCloseTo(DateTime.UtcNow.AddMonths(-6), TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// With no upper bound the range ends at the clock instant, and with no lower bound it reaches
    /// back from that same instant to the history floor.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenTheCallerNamesNoUpperBound_EndsAtTheClockInstant()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 20, 10, 0, 0, TimeSpan.Zero));
        var fixture = new Fixture(
            GlucoseWatermark,
            TreatmentWatermark,
            clock)
        { SwitchedOn = [SyncDataType.Glucose, SyncDataType.Boluses] };

        await fixture.RunAsync(new SyncRequest
        {
            From = null,
            To = null,
            DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses],
        });

        fixture.Sync.Until.Should().Be(clock.GetUtcNow().UtcDateTime);
    }

    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task SyncDataAsync_WhenAWindowNamesNoLowerBound_CrawlsFromSixMonthsBeforeTheClockInstant(string shape)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 20, 10, 0, 0, TimeSpan.Zero));
        var fixture = new Fixture(
            clock.GetUtcNow().UtcDateTime.AddDays(-3),
            clock.GetUtcNow().UtcDateTime.AddDays(-5),
            clock);

        await fixture.RunAsync(NoLowerBound.Request(
            shape, clock.GetUtcNow().UtcDateTime, [SyncDataType.Glucose, SyncDataType.Boluses]));

        fixture.Sync.Since.Should().Be(clock.GetUtcNow().UtcDateTime.AddMonths(-6));
    }

    /// <summary>
    /// MyLife gates its temp basals as state spans, so the sync card counts them there and a tenant
    /// who switched state spans off gets none published.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_CountsTempBasalsUnderStateSpans()
    {
        var fixture = new Fixture(TempBasalAt(new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc))) { SwitchedOn = [SyncDataType.StateSpans] };

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = TreatmentWatermark,
            DataTypes = [SyncDataType.StateSpans],
        });

        fixture.TempBasals.Should().ContainSingle();
        result.ItemsSynced.Should().Equal(new Dictionary<SyncDataType, int> { [SyncDataType.StateSpans] = 1 });
    }

    [Fact]
    public async Task SyncDataAsync_WithStateSpansSwitchedOff_PublishesNoTempBasals()
    {
        var fixture = new Fixture(TempBasalAt(new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc)));

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = TreatmentWatermark,
            DataTypes = [SyncDataType.TempBasals],
        });

        fixture.TempBasals.Should().BeEmpty();
        result.ItemsSynced.Should().NotContainKey(SyncDataType.TempBasals);
    }

    /// <summary>
    /// A temp basal publish deletes the stored spans its batch lacks, from its first start to its last. A batch is
    /// one month as MyLife answered it, so a month that was not read must reach no batch, nor widen another.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenAMonthFails_PublishesTheMonthsBeforeItApart_AndNothingOfThatMonth()
    {
        DateTime[] starts = [new(2026, 3, 10, 9, 0, 0, DateTimeKind.Utc), new(2026, 4, 10, 9, 0, 0, DateTimeKind.Utc), new(2026, 5, 10, 9, 0, 0, DateTimeKind.Utc)];
        var fixture = new Fixture([.. starts.Select(TempBasalAt)]);
        fixture.Sync.FailingMonth = "202605";

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = TreatmentWatermark,
            DataTypes = [SyncDataType.StateSpans],
        });

        result.Success.Should().BeFalse();
        fixture.TempBasalBatches.Select(batch => batch.Should().ContainSingle().Subject.StartTimestamp)
            .Should().Equal(starts[..2]);
    }

    /// <summary>A temp basal program that gives a percentage alone is no fault, and is not logged either.</summary>
    [Fact]
    public async Task SyncDataAsync_ReportsTheBasalEventsWithNoReadableRate_AndStoresThemWithAnUnknownOne()
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(
            EventAt(MyLifeEventType.BasalRate, at, info: "{}"),
            EventAt(MyLifeEventType.BasalRate, at.AddHours(1), info: "{\"BasalRate\":-1}"),
            EventAt(MyLifeEventType.BasalRate, at.AddHours(2), info: "{\"BasalRate\":0}"),
            EventAt(MyLifeEventType.TempBasal, at.AddHours(3), info: "{\"Percentage\":150,\"Minutes\":30}"),
            EventAt(MyLifeEventType.TempBasal, at.AddHours(4), info: "{\"Percentage\":150,\"ValueInUperH\":\"1.234,5\",\"Minutes\":30}"),
            EventAt(MyLifeEventType.TempBasal, at.AddHours(5), info: "{\"Minutes\":30}"),
            EventAt(MyLifeEventType.TempBasal, at.AddHours(6), info: "{\"Percentage\":50,\"ValueInUperH\":-1,\"Minutes\":30}"),
            EventAt(MyLifeEventType.TempBasal, at.AddHours(7), info: "{\"Percentage\":\"half\",\"Minutes\":30}"));

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = TreatmentWatermark,
            DataTypes = [SyncDataType.StateSpans],
        });

        fixture.TempBasals.Select(b => b.Rate).Should().Equal(null, null, 0.0, null, null, null, null, null);
        fixture.Logger.Warnings.Should().ContainSingle(message => message.Contains("6 basal events", StringComparison.Ordinal));
        result.DosesUnreadable.Should().Be(4, "one that was sent no number is only logged, as for Nightscout");
        result.ItemsUnreadable.Should().Be(0);
    }

    [Theory]
    [InlineData("{\"BasalRate\":0,8}", 1)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    public async Task SyncDataAsync_ReportsABasalRateInATextThatCannotBeParsed(string? info, int reported)
    {
        var fixture = new Fixture(EventAt(MyLifeEventType.BasalRate, new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc), info: info));

        var result = await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [SyncDataType.StateSpans] });

        result.Success.Should().BeTrue();
        result.DosesUnreadable.Should().Be(reported);
    }

    [Theory]
    [InlineData("1.234,5", 1)]
    [InlineData("", 0)]
    [InlineData("0.8", 0)]
    public async Task SyncDataAsync_ReportsABasalAmountThatCannotBeRead(string amount, int reported)
    {
        var fixture = new Fixture(EventAt(MyLifeEventType.Basal, new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc), value: amount));

        var result = await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [SyncDataType.StateSpans] });

        fixture.TempBasals.Should().ContainSingle();
        result.DosesUnreadable.Should().Be(reported);
    }

    [Theory]
    [InlineData("{\"BasalRate\":0.8}", false)]
    [InlineData("{\"BasalRate\":0}", false)]
    [InlineData("{}", true)]
    public async Task SyncDataAsync_ABasalRateThatCouldNotBeReadStandsUntilItIsReadOrDeleted(string info, bool deleted)
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        var store = new StoringConnectorPublisher();
        Task<SyncResult> SyncAsync(MyLifeEvent rate, DateTime from, SyncDataType type = SyncDataType.StateSpans) =>
            new Fixture(GlucoseWatermark, TreatmentWatermark, null, store, rate)
                .RunAsync(new SyncRequest { From = from, DataTypes = [type] });
        var unreadable = EventAt(MyLifeEventType.BasalRate, at, info: "{\"BasalRate\":\"1.234,5\"}");

        await SyncAsync(unreadable, TreatmentWatermark);

        var standing = store.Unread.Standing.Values.Should().ContainSingle().Subject;
        (standing.Kind, standing.At).Should().Be((UnreadRecordKind.Insulin, at));
        standing.Key.Should().NotContain("1.234");

        var later = EventAt(MyLifeEventType.BasalRate, at, info: info);
        later.Deleted = deleted;
        await SyncAsync(later, TreatmentWatermark, SyncDataType.Glucose);
        store.Unread.Standing.Should().ContainSingle("a sync without the basal reads none");
        await SyncAsync(unreadable, at.AddDays(5));
        store.Unread.Standing.Should().ContainSingle("a sync of later days does not judge it");

        await SyncAsync(later, deleted ? at.AddDays(5) : TreatmentWatermark);
        store.Unread.Standing.Should().BeEmpty();
    }

    [Fact]
    public async Task SyncDataAsync_ABasalRateThatCouldNotBeReadAfterTheRange_IsNotReported()
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(EventAt(MyLifeEventType.BasalRate, at.AddHours(1), info: "{}"));

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = TreatmentWatermark,
            To = at,
            DataTypes = [SyncDataType.StateSpans],
        });

        result.DosesUnreadable.Should().Be(0);
    }

    /// <summary>
    /// A cycle reads the whole month but publishes only what is new, so the program that a new rate belongs to is
    /// usually among the events it does not publish.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_ARateOfAProgramFromBeforeTheWindow_IsManual()
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(
            GlucoseWatermark, at, null, null,
            EventAt(MyLifeEventType.BasalRate, at.AddHours(-3), info: "{\"BasalRate\":0.8}"),
            EventAt(MyLifeEventType.TempBasal, at.AddHours(-1), info: "{\"Percentage\":50,\"Minutes\":120}"),
            EventAt(MyLifeEventType.BasalRate, at, info: "{\"BasalRate\":0.6}"));

        await fixture.RunAsync(new SyncRequest
        {
            From = at.AddMinutes(-5),
            To = at.AddMinutes(5),
            DataTypes = [SyncDataType.StateSpans],
        });

        var published = fixture.TempBasals.Should().ContainSingle().Subject;
        published.Rate.Should().Be(0.6);
        published.Origin.Should().Be(TempBasalOrigin.Manual);
    }

    [Theory]
    [InlineData("0.6", TempBasalOrigin.Manual)]
    [InlineData("0.8", TempBasalOrigin.Scheduled)]
    public async Task SyncDataAsync_ARateOfAProgramFromTheMonthBefore_IsReadAgainstThatMonth(
        string rate, TempBasalOrigin expected)
    {
        var monthStart = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(
            EventAt(MyLifeEventType.BasalRate, monthStart.AddHours(-30), info: "{\"BasalRate\":0.8}"),
            EventAt(MyLifeEventType.TempBasal, monthStart.AddHours(-2), info: "{\"Percentage\":50,\"Minutes\":240}"),
            EventAt(MyLifeEventType.Alert, monthStart.AddMinutes(-10), info: "Low reservoir"),
            EventAt(MyLifeEventType.BasalRate, monthStart.AddHours(1), info: $$"""{"BasalRate":{{rate}}}"""));

        await fixture.RunAsync(new SyncRequest
        {
            From = TreatmentWatermark,
            DataTypes = [SyncDataType.StateSpans],
        });

        fixture.TempBasals.Should().HaveCount(3, "a month's context is not published again");
        fixture.TempBasals[^1].Origin.Should().Be(expected);
    }

    private static readonly SyncDataType[] MealTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake];

    [Theory]
    [InlineData("{\"AmountOfBolus\":2.5}", false)]
    [InlineData("{\"AmountOfBolus\":0}", false)]
    [InlineData("{}", true)]
    public async Task SyncDataAsync_ABolusLeftOutStandsUntilItIsReadOrDeleted(string info, bool deleted)
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        var store = new StoringConnectorPublisher();
        Task<SyncResult> SyncAsync(MyLifeEvent bolus) => new Fixture(GlucoseWatermark, TreatmentWatermark, null, store, bolus)
            .RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [SyncDataType.Boluses] });

        await SyncAsync(EventAt(MyLifeEventType.BolusNormal, at, info: "{\"AmountOfBolus\":\"1.234,5\"}"));

        var standing = store.Unread.Standing.Values.Should().ContainSingle().Subject;
        (standing.Kind, standing.At).Should().Be((UnreadRecordKind.Insulin, at));

        var later = EventAt(MyLifeEventType.BolusNormal, at, info: info);
        later.Deleted = deleted;
        await SyncAsync(later);

        store.Unread.Standing.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncDataAsync_ADeletionBeforeTheWindowEndsABolusLeftOut_UnlessALiveOneTookItsPlace(bool replaced)
    {
        var at = new DateTime(2026, 3, 5, 9, 0, 0, DateTimeKind.Utc);
        var deleted = EventAt(MyLifeEventType.BolusNormal, at, info: "{}");
        deleted.Deleted = true;
        var unreadable = EventAt(MyLifeEventType.BolusNormal, at, info: "{\"AmountOfBolus\":\"1.234,5\"}");
        var store = new StoringConnectorPublisher();
        Task<SyncResult> SyncAsync(DateTime from, params MyLifeEvent[] events) =>
            new Fixture(GlucoseWatermark, TreatmentWatermark, null, store, events)
                .RunAsync(new SyncRequest { From = from, DataTypes = [SyncDataType.Boluses] });
        await SyncAsync(at.AddDays(-1), unreadable);
        store.Unread.Standing.Should().ContainSingle();

        await SyncAsync(at.AddDays(5), replaced ? [unreadable, deleted] : [deleted]);

        store.Unread.Standing.Should().HaveCount(replaced ? 1 : 0);
    }

    [Theory]
    [InlineData(10, 1)]
    [InlineData(-10, 0)]
    public async Task SyncDataAsync_ARunOfAnotherTreatmentTypeCountsTheBolusesLeftOutFromTheResumePointOn(int days, int expected)
    {
        var at = TreatmentWatermark.AddDays(days);
        var fixture = new Fixture(EventAt(MyLifeEventType.BolusNormal, at, info: "{\"AmountOfBolus\":\"1.234,5\"}"));

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = TreatmentWatermark.AddDays(-20),
            DataTypes = [SyncDataType.CarbIntake],
        });

        result.DosesUnreadable.Should().Be(expected);
    }

    [Fact]
    public async Task SyncDataAsync_ABasalProgramLeftOutStandsUntilTheNewestSettingsAreReadWhole()
    {
        var store = new StoringConnectorPublisher();
        Task<SyncResult> SyncAsync(int day, string active, string? rate, params SyncDataType[] types)
        {
            var fixture = new Fixture(GlucoseWatermark, TreatmentWatermark, null, store);
            fixture.Readouts.Add(new MyLifePumpSettingsReadout
            {
                Id = $"readout-{day}",
                DeviceSerialNumber = "pump-1",
                ActiveBasalProgramName = active,
                UploadDateTime = new DateTimeOffset(TreatmentWatermark.AddDays(day)).ToUnixTimeMilliseconds() * 10_000,
                BasalPrograms =
                [
                    new MyLifeBasalProgram { BasalProgramName = "Other", BasalProgramEntries = [new() { BasalRateUnitsPerHour = "1" }] },
                    new MyLifeBasalProgram { BasalProgramName = "Day", BasalProgramEntries = [new() { BasalRateUnitsPerHour = rate }] },
                ],
            });
            return fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [.. types] });
        }

        await SyncAsync(1, "Other", "x", SyncDataType.Profiles);
        var first = store.Unread.Standing.Values.Should().ContainSingle().Subject;
        (first.Name, first.IsActive).Should().Be(("Day", false));

        await SyncAsync(2, "Other", "x", SyncDataType.Profiles);
        store.Unread.Standing.Keys.Should().Equal([first.Key], "a readout that repeats a program is no new record");

        await SyncAsync(3, "Day", "x", SyncDataType.Profiles);
        var active = store.Unread.Standing.Values.Should().ContainSingle().Subject;
        active.IsActive.Should().BeTrue();
        active.Key.Should().NotBe(first.Key, "a program a person knows of is told of again once the pump runs it");

        var empty = new Fixture(GlucoseWatermark, TreatmentWatermark, null, store);
        empty.Readouts.Add(new MyLifePumpSettingsReadout { Id = "empty", UploadDateTime = new DateTimeOffset(TreatmentWatermark.AddDays(4)).ToUnixTimeMilliseconds() * 10_000 });
        await empty.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [SyncDataType.Profiles] });
        store.Unread.Standing.Should().ContainSingle("settings without programs change none");

        await SyncAsync(4, "Day", "0.8", SyncDataType.Boluses);
        store.Unread.Standing.Should().ContainSingle("a run without the profiles reads no program");

        await SyncAsync(4, "Day", "0.8", SyncDataType.Profiles);
        store.Unread.Standing.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task SyncDataAsync_CountsABolusWithNoReadableAmount_WhenItStoresBoluses(bool boluses, int expected)
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        SyncDataType[] types = boluses ? [.. MealTypes] : [SyncDataType.CarbIntake];
        var fixture = new Fixture(EventAt(MyLifeEventType.BolusNormal, at, info: "{\"AmountOfBolus\":\"1.234,5\"}"), BolusAt(at.AddHours(1))) { SwitchedOn = types };

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = TreatmentWatermark,
            DataTypes = [.. types],
        });

        result.DosesUnreadable.Should().Be(expected);
        fixture.Logger.Warnings.Count(message => message.Contains("Left out 1 boluses", StringComparison.Ordinal))
            .Should().Be(expected);
        result.Success.Should().BeTrue();
    }

    /// <summary>
    /// Carbs that the bolus names itself are stored with it, and the entry repeats them.
    /// </summary>
    [Theory]
    [InlineData("{\"AmountOfBolus\":2.5}", 30)]
    [InlineData("{\"AmountOfBolus\":2.5,\"CalcCarbs\":25}", 25)]
    public async Task SyncDataAsync_CarbsBesideABolusOfTheMonthBefore_AreStoredOnce(string bolus, double grams)
    {
        var monthStart = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        var store = new StoringConnectorPublisher();
        var fixture = new Fixture(
            GlucoseWatermark, TreatmentWatermark, null, store,
            EventAt(MyLifeEventType.BolusNormal, monthStart.AddSeconds(-30), info: bolus),
            EventAt(MyLifeEventType.CarbCorrection, monthStart.AddSeconds(30), "30"));

        await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [.. MealTypes] });

        store.Stored.Values.OfType<CarbIntake>().Should().ContainSingle().Which.Carbs.Should().Be(grams);
    }

    /// <summary>The reading after the bolus makes the bolus an earlier event than the last of its month.</summary>
    [Fact]
    public async Task SyncDataAsync_AnEntryThatRepeatsTheCarbsOfABolusBeforeTheLastEventOfTheMonth_IsNotStored()
    {
        var monthStart = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        var store = new StoringConnectorPublisher();
        var fixture = new Fixture(
            GlucoseWatermark, TreatmentWatermark, null, store,
            EventAt(MyLifeEventType.BolusNormal, monthStart.AddSeconds(-30), info: "{\"AmountOfBolus\":2.5,\"CalcCarbs\":40}"),
            EventAt(MyLifeEventType.Glucose, monthStart.AddSeconds(-10), "120"),
            EventAt(MyLifeEventType.CarbCorrection, monthStart.AddSeconds(20), "40"));

        await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [.. MealTypes] });

        store.Stored.Values.OfType<CarbIntake>().Should().ContainSingle().Which.Carbs.Should().Be(40);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task SyncDataAsync_JoinsACarbEntryToABolus_OnlyWhenTheSettingSaysSo(bool joinCarbs, int minutes)
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(BolusAt(at), EventAt(MyLifeEventType.CarbCorrection, at.AddMinutes(1), "30"));

        await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [.. MealTypes] }, joinCarbs);

        fixture.CarbIntakes.Should().ContainSingle().Which.Timestamp.Should().Be(at.AddMinutes(minutes));
    }

    /// <summary>The source answers with the whole month, so the start of the window is kept here.</summary>
    [Fact]
    public async Task SyncDataAsync_StoresFromTheFirstInstantOfTheWindow()
    {
        var from = new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(
            from + CatchUpOverlap, from + CatchUpOverlap, null, null,
            EventAt(MyLifeEventType.Glucose, from.AddMilliseconds(-1), "110"),
            EventAt(MyLifeEventType.Glucose, from, "120"),
            BolusAt(from.AddMilliseconds(-1)),
            BolusAt(from),
            TempBasalAt(from.AddMilliseconds(-1)),
            TempBasalAt(from));

        await fixture.RunAsync(new SyncRequest
        {
            From = from,
            To = from.AddDays(20),
            DataTypes = [SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.StateSpans],
        });

        fixture.Readings.Select(r => (r.Timestamp, r.Mgdl)).Should().Equal((from, 120d));
        fixture.Boluses.Select(b => b.Timestamp).Should().Equal(from);
        fixture.TempBasals.Select(b => b.StartTimestamp).Should().Equal(from);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task SyncDataAsync_DeletesTheCarbsOfADeletedBolus_OnlyOnceThoseOfItsEntryAreStored(bool stored, int deletes)
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        var bolus = EventAt(MyLifeEventType.BolusNormal, at, info: "{\"AmountOfBolus\":2.5,\"CalcCarbs\":30}");
        bolus.Deleted = true;
        var fixture = new Fixture(bolus, EventAt(MyLifeEventType.CarbCorrection, at.AddMinutes(1), "30")) { StoresCarbs = stored };

        var result = await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [.. MealTypes] });

        result.Success.Should().Be(stored);
        var ofBolus = MyLifeFactory.TreatmentId(MyLifeMapperHelpers.BuildEventKey(bolus));
        var ofEntry = fixture.CarbIntakes.Should().ContainSingle().Which.LegacyId!;
        fixture.Treatments.Verify(t => t.DeleteTreatmentsAsync(
            It.IsAny<string>(), It.Is<IReadOnlySet<string>>(ids => ids.Contains(ofBolus) && !ids.Contains(ofEntry)),
            It.IsAny<CancellationToken>()), Times.Exactly(deletes));
        fixture.Treatments.Verify(t => t.DeleteTreatmentsAsync(
            It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()), Times.Exactly(deletes));
    }

    /// <summary>A bolus event holds a bolus, its carbs and its calculation; those of a switch that is off stay.</summary>
    [Theory]
    [InlineData(SyncDataType.Boluses, typeof(Bolus))]
    [InlineData(SyncDataType.CarbIntake, typeof(CarbIntake))]
    [InlineData(SyncDataType.BolusCalculations, typeof(BolusCalculation))]
    public async Task SyncDataAsync_ADeletedBolus_LeavesTheRecordsTheRunDoesNotSync(SyncDataType off, Type record)
    {
        var bolus = EventAt(
            MyLifeEventType.BolusNormal, new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc), info: "{\"AmountOfBolus\":2.5,\"CalcCarbs\":30}");
        bolus.Deleted = true;
        var fixture = new Fixture(bolus);
        List<IReadOnlySet<Type>> left = [];
        fixture.Treatments.Setup(t => t.DeleteTreatmentsAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => left.Add(SwitchedOffRecords.Types)).ReturnsAsync(1);
        SyncDataType[] all = [SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.BolusCalculations];

        await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, To = TreatmentWatermark.AddYears(1), DataTypes = [.. all.Except([off])] });

        left.Should().NotBeEmpty();
        left[0].Should().Contain(record);
        left[0].Should().NotContain(
            new[] { typeof(Bolus), typeof(CarbIntake), typeof(BolusCalculation) }.Except([record]));
    }

    /// <summary>Nothing is left to write then, so only the settling of the meal can fail or be announced.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncDataAsync_WhenAnEntryIsDeleted_AnnouncesTheSettledMealAndReportsAFailure(bool stored)
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        var entry = EventAt(MyLifeEventType.CarbCorrection, at.AddMinutes(1), "30");
        entry.Deleted = true;
        var fixture = new Fixture(BolusAt(at), entry) { StoresCarbs = stored };

        var result = await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [.. MealTypes] });

        result.Success.Should().Be(stored);
        result.Errors.Should().Equal(stored ? [] : ["CarbIntake publish failed"]);
        fixture.Treatments.Verify(t => t.PublishMealCarbsAsync(
            It.IsAny<IEnumerable<CarbIntake>>(), It.IsAny<IReadOnlyList<MealEntry>>(), It.IsAny<string>(),
            WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ScheduledRun_WhenGlucoseIsBehindTreatments_StoresTheReadingsBetweenThePoints()
    {
        var between = new DateTime(2026, 4, 15, 9, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(
            between.AddDays(-1), between.AddDays(30), null, null, EventAt(MyLifeEventType.Glucose, between, "120"));

        await fixture.RunScheduledAsync();

        fixture.Readings.Should().ContainSingle().Which.Timestamp.Should().Be(between);
    }

    [Fact]
    public async Task SyncDataAsync_ACarbEntryOfTheMonthBefore_IsNotStoredAgainWithABolus()
    {
        var monthStart = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(
            EventAt(MyLifeEventType.CarbCorrection, monthStart.AddSeconds(-30), "30"), BolusAt(monthStart.AddSeconds(30)));

        await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [.. MealTypes] });

        fixture.CarbIntakes.Should().ContainSingle();
    }

    [Fact]
    public async Task SyncDataAsync_ARateOfTheMonthBefore_StillCoversTheAmounts()
    {
        var monthStart = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(
            EventAt(MyLifeEventType.BasalRate, monthStart.AddHours(-2), info: "{\"BasalRate\":0.8}"),
            EventAt(MyLifeEventType.Alert, monthStart.AddMinutes(-10), info: "Low reservoir"),
            EventAt(MyLifeEventType.Basal, monthStart.AddHours(1), "0.5"),
            EventAt(MyLifeEventType.Basal, monthStart.AddHours(23), "0.6"));

        await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [SyncDataType.StateSpans] });

        fixture.TempBasals.Select(b => b.Rate).Should().Equal(0.8, 0.6);
    }

    [Theory]
    [InlineData("0.6", TempBasalOrigin.Manual)]
    [InlineData("0.8", TempBasalOrigin.Scheduled)]
    public async Task SyncDataAsync_AnAmountOfAProgramFromTheMonthBefore_IsReadAgainstThatMonth(
        string amount, TempBasalOrigin expected)
    {
        var monthStart = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(
            EventAt(MyLifeEventType.Basal, monthStart.AddHours(-30), "0.8"),
            EventAt(MyLifeEventType.TempBasal, monthStart.AddHours(-2), info: "{\"Percentage\":50,\"Minutes\":240}"),
            EventAt(MyLifeEventType.Alert, monthStart.AddMinutes(-10), info: "Low reservoir"),
            EventAt(MyLifeEventType.Basal, monthStart.AddHours(1), amount));

        await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [SyncDataType.StateSpans] });

        fixture.TempBasals[^1].Origin.Should().Be(expected);
    }

    /// <summary>
    /// A cycle that resumes on the first day of a month asks for the month before while a temp basal of it can still run,
    /// and stores nothing of it. Later in the month it asks for no month more.
    /// </summary>
    [Theory]
    [InlineData(22, "202603", TempBasalOrigin.Manual)]
    [InlineData(26, "202604", TempBasalOrigin.Scheduled)]
    public async Task ScheduledRun_OnTheFirstDayOfAMonth_KnowsAProgramOfTheMonthBefore_AndStoresNoDoseOrRateOfIt(
        int hours, string firstMonth, TempBasalOrigin expected)
    {
        var monthStart = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        var resume = monthStart.AddHours(hours);
        var fixture = new Fixture(
            GlucoseWatermark, resume, null, null,
            BolusAt(monthStart.AddHours(-3)),
            EventAt(MyLifeEventType.BasalRate, monthStart.AddHours(-2), info: "{\"BasalRate\":0.8}"),
            EventAt(MyLifeEventType.TempBasal, monthStart.AddMinutes(-30), info: "{\"Percentage\":50,\"Minutes\":1440}"),
            EventAt(MyLifeEventType.BasalRate, resume.AddMinutes(30), info: "{\"BasalRate\":0.6}"));

        (await fixture.RunScheduledAsync()).Success.Should().BeTrue();

        fixture.Sync.Since.ToString("yyyyMM", CultureInfo.InvariantCulture).Should().Be(firstMonth);
        fixture.Boluses.Should().BeEmpty();
        fixture.TempBasals.Should().ContainSingle().Which.Origin.Should().Be(expected);
    }

    /// <summary>A program can start in the month before the window, so that month is read on the first day of the next.</summary>
    [Theory]
    [InlineData(SyncDataType.StateSpans, -1)]
    [InlineData(SyncDataType.Boluses, 0)]
    public async Task SyncDataAsync_ReadsADayMoreForTheBasalContext(SyncDataType type, int days)
    {
        var from = new DateTime(2026, 4, 1, 1, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(GlucoseWatermark, from + CatchUpOverlap, null, null, TempBasalAt(from.AddHours(-3))) { SwitchedOn = [type] };

        await fixture.RunAsync(new SyncRequest { From = from, To = from.AddHours(1), DataTypes = [type] });

        fixture.Sync.Since.Should().Be(from.AddDays(days));
        fixture.TempBasals.Should().BeEmpty("the context is not published");
    }

    [Fact]
    public async Task SyncDataAsync_ABasalProgramThatCannotBeRead_IsNamedAndKeepsItsStoredVersion()
    {
        var fixture = new Fixture();
        fixture.Readouts.Add(new MyLifePumpSettingsReadout
        {
            Id = "readout-1",
            UploadDateTime = new DateTimeOffset(TreatmentWatermark).ToUnixTimeMilliseconds() * 10_000,
            ActiveBasalProgramName = "Day",
            BasalPrograms =
            [
                new MyLifeBasalProgram
                {
                    BasalProgramName = "Day",
                    BasalProgramEntries = [new MyLifeBasalProgramEntry { BasalRateUnitsPerHour = "x" }],
                },
            ],
        });
        fixture.Metadata
            .Setup(m => m.GetStoredBasalSchedulesAsync(
                DataSources.MyLifeConnector, It.Is<IReadOnlyCollection<string>>(names => names.Single() == "Day"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new BasalSchedule
                {
                    ProfileName = "Day",
                    Timestamp = TreatmentWatermark.AddDays(-1),
                    Entries = [new ScheduleEntry { TimeAsSeconds = 0, Value = 0.8 }],
                },
            ]);
        var published = new List<Profile>();
        fixture.Metadata
            .Setup(m => m.PublishProfilesAsync(
                It.IsAny<IEnumerable<Profile>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Profile>, string, WriteOrigin, CancellationToken>((profiles, _, _, _) => published.AddRange(profiles))
            .ReturnsAsync(true);

        var result = await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [SyncDataType.Profiles] });

        result.UnreadableBasalPrograms.Should().Equal(new UnreadableBasalProgram("Day", true, true));
        published.Should().ContainSingle().Which.Store["Day"].Basal!.Select(entry => entry.Value).Should().Equal(0.8);
    }

    [Fact]
    public async Task SyncDataAsync_WhenTheStoredVersionsCannotBeRead_SendsNoProfile()
    {
        var fixture = new Fixture();
        fixture.Readouts.Add(new MyLifePumpSettingsReadout
        {
            Id = "readout-1",
            BasalPrograms =
            [
                new MyLifeBasalProgram
                {
                    BasalProgramName = "Day",
                    BasalProgramEntries = [new MyLifeBasalProgramEntry { BasalRateUnitsPerHour = "x" }],
                },
            ],
        });
        fixture.Metadata
            .Setup(m => m.GetStoredBasalSchedulesAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The store is down"));

        var result = await fixture.RunAsync(new SyncRequest { From = TreatmentWatermark, DataTypes = [SyncDataType.Profiles] });

        result.Success.Should().BeFalse();
        fixture.Metadata.Verify(m => m.PublishProfilesAsync(
            It.IsAny<IEnumerable<Profile>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void AStoredConfigurationWithTheRemovedTempBasalSettings_StillLoads()
    {
        using var stored = JsonDocument.Parse(
            """{"enableTempBasalConsolidation":true,"tempBasalConsolidationWindowMinutes":5,"enableMealCarbConsolidation":false}""");
        var config = new MyLifeConnectorConfiguration();

        ConnectorConfigurationBinder.ApplyJsonToConfig(stored, config);

        config.EnableMealCarbConsolidation.Should().BeFalse();
    }

    /// <summary>
    /// A scheduled run streams from the family furthest behind. Once the first run has published
    /// the stranded bolus, the second streams only from it, less the catch-up overlap
    /// and the day of basal context.
    /// </summary>
    [Fact]
    public async Task ScheduledSyncTwice_SecondRunStreamsOnlyFromTheFirstRunsNewestTreatment()
    {
        var strandedBolus = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(BolusAt(strandedBolus));

        (await fixture.RunScheduledAsync()).Success.Should().BeTrue();
        var firstSince = fixture.Sync.Since;
        (await fixture.RunScheduledAsync()).Success.Should().BeTrue();

        firstSince.Should().Be(TreatmentWatermark - CatchUpOverlap - TempBasal.MaxDuration);
        fixture.Sync.Since.Should().Be(strandedBolus - CatchUpOverlap - TempBasal.MaxDuration);
    }

    /// <summary>
    /// On a scheduled run each family filters the one month stream at its own resume point. The
    /// stream starts at the earlier of the two, so glucose behind treatments widens it, but a
    /// treatment between the two points is older than the newest stored treatment and is not
    /// published again.
    /// </summary>
    [Fact]
    public async Task ScheduledRun_WhenGlucoseIsBehindTreatments_FiltersTreatmentsAtTheirOwnPoint()
    {
        var glucoseWatermark = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var treatmentWatermark = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var betweenThePoints = new DateTime(2026, 4, 15, 9, 0, 0, DateTimeKind.Utc);
        var afterBoth = new DateTime(2026, 6, 15, 9, 0, 0, DateTimeKind.Utc);
        var fixture = new Fixture(
            glucoseWatermark, treatmentWatermark, null, null, BolusAt(betweenThePoints), BolusAt(afterBoth));

        (await fixture.RunScheduledAsync()).Success.Should().BeTrue();

        fixture.Sync.Since.Should().Be(glucoseWatermark - CatchUpOverlap,
            "the stream still reaches back to the family furthest behind");
        fixture.Boluses.Should().ContainSingle().Which.Timestamp.Should().Be(afterBoth);
    }

    [Fact]
    public async Task SyncDataAsync_SecondSyncOfTheSameEvents_StoresNoNewRow()
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        var store = new StoringConnectorPublisher();
        var fixture = new Fixture(
            GlucoseWatermark, TreatmentWatermark, null, store,
            new MyLifeEvent
            {
                EventTypeId = MyLifeEventType.Glucose,
                EventDateTime = new DateTimeOffset(at).ToUnixTimeMilliseconds() * 10_000,
                Value = "120",
                PatientId = "patient-1",
                DeviceId = "device-1",
            },
            BolusAt(at.AddMinutes(10)),
            new MyLifeEvent
            {
                EventTypeId = MyLifeEventType.NeedlePriming,
                EventDateTime = new DateTimeOffset(at.AddMinutes(20)).ToUnixTimeMilliseconds() * 10_000,
                PatientId = "patient-1",
                DeviceId = "device-1",
            },
            TempBasalAt(at.AddMinutes(30)),
            EventAt(MyLifeEventType.CarbCorrection, at.AddMinutes(40), "30"),
            EventAt(MyLifeEventType.ManualGlucose, at.AddMinutes(50), "95"),
            EventAt(MyLifeEventType.Alert, at.AddMinutes(60), info: "Low reservoir"),
            EventAt(
                MyLifeEventType.BolusNormal, at.AddMinutes(70), "3",
                "{\"AmountOfBolus\":3,\"BolusIsCalculated\":true,\"CalcCarbs\":40,\"CalcBG\":150,"
                + "\"CalcIOB\":0.5,\"SuggestedMealBolus\":3}"));
        fixture.Readouts.Add(new MyLifePumpSettingsReadout
        {
            Id = "readout-1",
            DeviceSerialNumber = "SN-1",
            ActiveBasalProgramName = "Day",
            UploadDateTime = new DateTimeOffset(at).ToUnixTimeMilliseconds() * 10_000,
            BasalPrograms =
            [
                new MyLifeBasalProgram
                {
                    BasalProgramName = "Day",
                    BasalProgramEntries = [new MyLifeBasalProgramEntry { Hour = 0, Minute = 0, BasalRateUnitsPerHour = "0.8" }],
                },
            ],
        });
        var request = new SyncRequest
        {
            From = TreatmentWatermark,
            DataTypes =
            [
                SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.DeviceEvents, SyncDataType.StateSpans,
                SyncDataType.CarbIntake, SyncDataType.ManualBG, SyncDataType.BolusCalculations,
                SyncDataType.Notes, SyncDataType.Profiles,
            ],
        };

        (await fixture.RunAsync(request)).Success.Should().BeTrue();
        var stored = store.Stored.Keys.ToList();
        var offered = store.Offered;
        (await fixture.RunAsync(request)).Success.Should().BeTrue();

        stored.Select(k => k.Type).Distinct().Should().Contain(
            [
                nameof(SensorGlucose), nameof(Bolus), nameof(DeviceEvent), nameof(TempBasal), nameof(CarbIntake),
                nameof(BGCheck), nameof(BolusCalculation), nameof(Note), nameof(ProfileActivation),
            ]);
        store.Offered.Should().BeEquivalentTo(offered.ToDictionary(o => o.Key, o => o.Value * 2));
        store.Unkeyed.Should().BeEmpty();
        store.Stored.Keys.Should().BeEquivalentTo(stored);
    }

    private static MyLifeEvent TempBasalAt(DateTime at) => new()
    {
        EventTypeId = MyLifeEventType.TempBasal,
        EventDateTime = new DateTimeOffset(at).ToUnixTimeMilliseconds() * 10_000,
        InformationFromDevice = "{\"ValueInUperH\": 1.5, \"Minutes\": 30}",
        PatientId = "patient-1",
        DeviceId = "device-1",
    };

    private static MyLifeEvent EventAt(MyLifeEventType type, DateTime at, string? value = null, string? info = null) => new()
    {
        EventTypeId = type,
        EventDateTime = new DateTimeOffset(at).ToUnixTimeMilliseconds() * 10_000,
        InformationFromDevice = info,
        Value = value,
        PatientId = "patient-1",
        DeviceId = "device-1",
    };

    /// <summary>The names go into an issue about where mylife says what a dual bolus gave at once, so no value may be with them.</summary>
    [Fact]
    public async Task SyncDataAsync_LogsOnceTheNamesOfTheFieldsOfDualBolusesItDoesNotRead()
    {
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
        MyLifeEvent Dual(DateTime time, string info)
        {
            var ev = BolusAt(time);
            (ev.EventTypeId, ev.InformationFromDevice) = (MyLifeEventType.BolusDual, info);
            return ev;
        }
        var normal = BolusAt(at.AddHours(1));
        normal.InformationFromDevice = """{"AmountOfBolus":2.5,"OfANormalBolus":1}""";
        var fixture = new Fixture(
            Dual(at, """{"AmountOfBolus":5,"DurationInMinutes":120,"Carbs":40,"FirstPart":4711,"Jane Doe":1,"a\nb":2}"""),
            Dual(at.AddDays(40), """{"AmountOfBolus":5,"DurationInMinutes":120,"FirstPart":4712,"Another":"4713"}"""),
            normal);

        await fixture.RunAsync(new SyncRequest { From = at.AddDays(-1), DataTypes = [SyncDataType.Boluses] });

        fixture.Logger.Messages.Where(m => m.Contains("dual", StringComparison.OrdinalIgnoreCase)).Should().ContainSingle()
            .Which.Should().EndWith(": Another, FirstPart");
        fixture.Logger.Text.Should().NotContain(text => text.Contains("471") || text.Contains("Jane"));
    }

    [Fact]
    public async Task SyncDataAsync_LogsNoFieldsWhenEveryOneOfADualBolusIsRead()
    {
        var dual = BolusAt(new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc));
        (dual.EventTypeId, dual.InformationFromDevice) =
            (MyLifeEventType.BolusDual, """{"AmountOfBolus":5,"DurationInMinutes":120,"BolusIsCalculated":"false","CalcCarbs":0,"CalcCarb":0,"Carbs":0,"SuggestedMealBolus":0,"CalcBG":0,"CalcIOB":0}""");
        var fixture = new Fixture(dual);

        await fixture.RunAsync(new SyncRequest { From = BeforeTheDual, DataTypes = [SyncDataType.Boluses] });

        fixture.Logger.Messages.Should().NotContain(m => m.Contains("dual", StringComparison.OrdinalIgnoreCase));
    }

    private static readonly DateTime BeforeTheDual = new(2026, 3, 14, 0, 0, 0, DateTimeKind.Utc);

    private static MyLifeEvent BolusAt(DateTime at) => new()
    {
        EventTypeId = MyLifeEventType.BolusNormal,
        EventDateTime = new DateTimeOffset(at).ToUnixTimeMilliseconds() * 10_000,
        InformationFromDevice = "{\"AmountOfBolus\":2.5}",
        Value = "2.5",
        PatientId = "patient-1",
        DeviceId = "device-1",
    };

    /// <summary>
    /// A MyLife sync whose month stream is stubbed: it records the window it was asked for and
    /// serves the events under test whatever that window is, so the bounds the connector applies
    /// to each family are what the assertions read.
    /// </summary>
    private sealed class Fixture
    {
        private readonly MyLifeConnectorService _service;

        public RecordingSyncService Sync { get; private set; } = null!;

        public ListLogger<MyLifeConnectorService> Logger { get; } = new();

        public List<Bolus> Boluses { get; } = [];

        public List<CarbIntake> CarbIntakes { get; } = [];

        public List<MyLifePumpSettingsReadout> Readouts { get; } = [];

        public List<TempBasal> TempBasals { get; } = [];

        public List<List<TempBasal>> TempBasalBatches { get; } = [];

        public List<SensorGlucose> Readings { get; } = [];

        public Mock<IMetadataPublisher> Metadata { get; } = new();

        public Mock<ITreatmentPublisher> Treatments { get; } = new();

        /// <summary>Whether the store takes the carbs it is given.</summary>
        public bool StoresCarbs { get; init; } = true;

        public Fixture(params MyLifeEvent[] events)
            : this(GlucoseWatermark, TreatmentWatermark, null, null, events)
        {
        }

        public Fixture(
            DateTime glucoseWatermark,
            DateTime treatmentWatermark,
            TimeProvider? clock = null,
            IConnectorPublisher? store = null,
            params MyLifeEvent[] events)
        {
            Treatments
                .Setup(p => p.GetLatestTreatmentTimestampAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Boluses.Count > 0 ? Boluses.Max(b => b.Timestamp) : treatmentWatermark);
            Treatments
                .Setup(p => p.PublishBolusesAsync(
                    It.IsAny<IEnumerable<Bolus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(),
                    It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Bolus>, string, WriteOrigin, CancellationToken>(
                    (records, _, _, _) => Boluses.AddRange(records))
                .ReturnsAsync(true);
            Treatments
                .Setup(p => p.PublishMealCarbsAsync(
                    It.IsAny<IEnumerable<CarbIntake>>(), It.IsAny<IReadOnlyList<MealEntry>>(),
                    It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<CarbIntake>, IReadOnlyList<MealEntry>, string, WriteOrigin, CancellationToken>(
                    (records, _, _, _, _) => CarbIntakes.AddRange(records))
                .ReturnsAsync(() => StoresCarbs);
            Treatments
                .Setup(p => p.PublishTempBasalsAsync(
                    It.IsAny<IEnumerable<TempBasal>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(),
                    It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>(), It.IsAny<bool>(),
                    It.IsAny<Func<string, SourcePosition?>?>(), It.IsAny<bool>()))
                .Callback<IEnumerable<TempBasal>, string, WriteOrigin, CancellationToken, IReadOnlySet<string>?, bool, Func<string, SourcePosition?>?, bool>(
                    (records, _, _, _, _, _, _, _) =>
                    {
                        TempBasals.AddRange(records);
                        TempBasalBatches.Add([.. records]);
                    })
                .ReturnsAsync(true);

            var glucose = new Mock<IGlucosePublisher>();
            glucose
                .Setup(p => p.GetLatestEntryTimestampAsync(
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(glucoseWatermark);
            glucose
                .Setup(p => p.PublishSensorGlucoseAsync(
                    It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(),
                    It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>(
                    (records, _, _, _) => Readings.AddRange(records))
                .ReturnsAsync(true);

            var publisher = new Mock<IConnectorPublisher>();
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.Setup(p => p.Glucose).Returns(glucose.Object);
            publisher.Setup(p => p.Treatments).Returns(Treatments.Object);
            publisher.Setup(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
            publisher.Setup(p => p.Metadata).Returns(Metadata.Object);

            var http = new HttpClient(new SoapStubHandler(loginSucceeds: true));
            (_service, _, _) = MyLifeSyncHarness.BuildService(
                http,
                Guid.NewGuid(),
                soapClient => Sync = new RecordingSyncService(soapClient, events, Readouts),
                store ?? publisher.Object,
                clock,
                Logger);
        }

        private static MyLifeConnectorConfiguration Config(bool joinCarbs = true) => new()
        {
            EnableMealCarbConsolidation = joinCarbs,
            Username = "user@example.com",
            Password = "secret",
            PatientId = "patient-1",
        };

        /// <summary>The types switched on, or null for all.</summary>
        public SyncDataType[]? SwitchedOn { get; init; }

        public Task<SyncResult> RunAsync(SyncRequest request, bool joinCarbs = true) =>
            _service.SyncDataAsync(
                request, SwitchedOn is { } types ? Config(joinCarbs).Only(types) : Config(joinCarbs), CancellationToken.None);

        public Task<SyncResult> RunScheduledAsync() => _service.SyncDataAsync(Config(), CancellationToken.None);
    }

    private sealed class RecordingSyncService(
        MyLifeSoapClient soapClient, IReadOnlyList<MyLifeEvent> events,
        IReadOnlyList<MyLifePumpSettingsReadout> readouts)
        : MyLifeSyncService(soapClient, NullLogger<MyLifeSyncService>.Instance)
    {
        public override Task<IReadOnlyList<MyLifePumpSettingsReadout>> FetchPumpSettingsAsync(
            string serviceUrl, string authToken, string patientId, CancellationToken cancellationToken)
            => Task.FromResult(readouts);

        public DateTime Since { get; private set; }
        public DateTime Until { get; private set; }

        /// <summary>The month whose request fails, or null.</summary>
        public string? FailingMonth { get; set; }

        public override async IAsyncEnumerable<MyLifeMonthBatch> FetchEventsPerMonthAsync(
            string serviceUrl, string authToken, string patientId, DateTime since, DateTime until,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Since = since;
            Until = until;
            await Task.CompletedTask;
            var months = events
                .GroupBy(e => MonthOf(DateTimeOffset.FromUnixTimeMilliseconds(e.EventDateTime / 10_000).UtcDateTime))
                .Where(month => string.CompareOrdinal(month.Key, MonthOf(since)) >= 0
                    && string.CompareOrdinal(month.Key, MonthOf(until)) <= 0)
                .OrderBy(month => month.Key, StringComparer.Ordinal);
            foreach (var month in months)
            {
                if (month.Key == FailingMonth)
                    throw new HttpRequestException("MyLife did not answer");
                yield return new MyLifeMonthBatch(month.Key, [.. month]);
            }
        }

        private static string MonthOf(DateTime time) => time.ToString("yyyyMM", CultureInfo.InvariantCulture);
    }
}
