using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
/// The crawl marks and the full-reconcile stamp kept in the connector's resume state, driven over
/// the shared rig.
/// </summary>
public class NightscoutConnectorStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 30, 0, TimeSpan.Zero);

    private static readonly string Treatments = $$"""
        [{"_id":"t1","syncIdentifier":"loop-t1","enteredBy":"Loop","eventType":"Carb Correction","carbs":20,"created_at":"{{Now.AddMinutes(-60).UtcDateTime:o}}"},
         {"_id":"t2","syncIdentifier":"loop-t2","enteredBy":"Loop","eventType":"Carb Correction","carbs":15,"created_at":"{{Now.AddMinutes(-30).UtcDateTime:o}}"}]
        """;

    private static readonly string Entries = $$"""
        [{"_id":"e1","type":"sgv","sgv":120,"date":{{Now.AddMinutes(-10).ToUnixTimeMilliseconds()}},"dateString":"{{Now.AddMinutes(-10).UtcDateTime:o}}"},
         {"_id":"e2","type":"sgv","sgv":125,"date":{{Now.AddMinutes(-5).ToUnixTimeMilliseconds()}},"dateString":"{{Now.AddMinutes(-5).UtcDateTime:o}}"}]
        """;

    private static readonly List<SyncDataType> Types = [SyncDataType.Glucose, SyncDataType.CarbIntake];

    private static NightscoutConnectorConfiguration Config() => new() { Url = "https://ns.example", ApiSecret = "secret" };

    /// <summary>
    /// Serves each collection's records to the first read of it and nothing after, as a crawl
    /// reaching the end. The sign-in probe reads one entry first.
    /// </summary>
    private static FakeHttpHandler Source() =>
        new FakeHttpHandler(_ => FakeHttpHandler.Json("[]"))
            .On("/api/v1/treatments.json", FakeHttpHandler.Json(Treatments), FakeHttpHandler.Json("[]"))
            .On("/api/v1/entries.json", FakeHttpHandler.Json(Entries), FakeHttpHandler.Json(Entries), FakeHttpHandler.Json("[]"));

    private static NightscoutConnectorService Service(FakeHttpHandler handler, IConnectorPublisher publisher)
    {
        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

        return new NightscoutConnectorService(
            new HttpClient(handler),
            Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            registration.Object,
            new NightscoutLookups(),
            SettableTenantAccessor.Resolved(),
            new FakeTimeProvider(Now),
            publisher);
    }

    [Fact]
    public async Task Second_sync_of_the_same_window_offers_every_record_again_and_stores_no_new_row()
    {
        var store = new StoringConnectorPublisher();
        var request = new SyncRequest { From = Now.UtcDateTime.AddHours(-2), To = Now.UtcDateTime, DataTypes = Types };

        (await Service(Source(), store).SyncDataAsync(request, Config(), CancellationToken.None)).Success.Should().BeTrue();
        var stored = store.Stored.Keys.ToList();
        var offered = store.Offered;
        (await Service(Source(), store).SyncDataAsync(request, Config(), CancellationToken.None)).Success.Should().BeTrue();

        offered.Values.Sum().Should().Be(4, "two entries and two treatments");
        store.Offered.Should().BeEquivalentTo(offered.ToDictionary(o => o.Key, o => o.Value * 2));
        store.Unkeyed.Should().BeEmpty();
        store.Stored.Keys.Should().BeEquivalentTo(stored);
    }

    /// <summary>
    /// A reset run after a scheduled one reads the window it was given, offers every record again
    /// and stores none twice. What it forgets is pinned by the reconcile and base reset tests.
    /// </summary>
    [Fact]
    public async Task A_reset_run_after_a_scheduled_run_offers_every_record_again()
    {
        var store = new StoringConnectorPublisher();
        var state = (InMemoryConnectorStateStore)store.State;

        (await Service(Source(), store).SyncDataAsync(Config(), CancellationToken.None)).Success.Should().BeTrue();
        var stored = store.Stored.Keys.ToList();
        var offered = store.Offered;
        state.Resume.Should().NotBeEmpty("a scheduled run records where it stands");

        var reset = SyncRequest.Reset(Now.UtcDateTime.AddHours(-2), Now.UtcDateTime, Types);
        (await Service(Source(), store).SyncDataAsync(reset, Config(), CancellationToken.None)).Success.Should().BeTrue();

        store.Offered.Should().BeEquivalentTo(offered.ToDictionary(
            o => o.Key, o => o.Value + offered.GetValueOrDefault(o.Key)));
        store.Stored.Keys.Should().BeEquivalentTo(stored);
    }

    /// <summary>
    /// A reset of glucose alone re-pulls only glucose, so it leaves the treatment family's crawl
    /// state, owed and reached, and the treatment reconcile stamp as they were.
    /// </summary>
    [Fact]
    public async Task A_reset_of_glucose_alone_leaves_the_treatment_marks_untouched()
    {
        var store = new StoringConnectorPublisher();
        var state = (InMemoryConnectorStateStore)store.State;
        var owedFrom = Now.UtcDateTime.AddYears(-2);
        state.Resume["Treatments"] = owedFrom;
        state.Resume["Treatments.GapFrom"] = owedFrom.AddDays(30);
        state.Resume["Treatments.GapTo"] = owedFrom.AddDays(60);
        state.Resume["Treatments.Through"] = Now.UtcDateTime.AddHours(-1);
        state.Resume["TreatmentsFullReconcile"] = Now.UtcDateTime.AddMinutes(-20);
        state.Resume["Glucose.Through"] = Now.UtcDateTime.AddHours(-1);
        var treatmentsBefore = state.Resume.Where(m => m.Key.StartsWith("Treatments", StringComparison.Ordinal)).ToList();

        var reset = SyncRequest.Reset(Now.UtcDateTime.AddHours(-2), Now.UtcDateTime, [SyncDataType.Glucose]);
        (await Service(Source(), store).SyncDataAsync(reset, Config(), CancellationToken.None)).Success.Should().BeTrue();

        state.Resume.Where(m => m.Key.StartsWith("Treatments", StringComparison.Ordinal))
            .Should().BeEquivalentTo(treatmentsBefore);
        state.Resume.Should().NotContainKey("Glucose.Through", "the reset run crawled glucose");
        store.Offered.Keys.Should().ContainSingle("the run fetched glucose alone");
    }

    /// <summary>
    /// A range that starts above what is stored records what it left out for every family it read, and the next
    /// scheduled run asks the source for it. Gluroo runs the same code.
    /// </summary>
    [Fact]
    public async Task A_range_above_the_stored_records_owes_the_days_before_it_and_the_next_run_asks_for_them()
    {
        var stored = Now.UtcDateTime.AddDays(-10);
        var from = Now.UtcDateTime.AddDays(-2);
        var store = new StoringConnectorPublisher { Watermark = stored };
        var state = (InMemoryConnectorStateStore)store.State;
        var owedFrom = stored.AddMinutes(-5);

        var result = await Service(Source(), store).SyncDataAsync(
            new SyncRequest { From = from, To = Now.UtcDateTime, DataTypes = [.. Types, SyncDataType.DeviceStatus, SyncDataType.Activity] },
            Config(), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.HistoryToCome.Should().Be(new HistoryStretch(owedFrom, from));
        state.Resume.Should().BeEquivalentTo(new Dictionary<string, DateTime>
        {
            ["Glucose.GapFrom"] = owedFrom,
            ["Glucose.GapTo"] = from,
            ["Treatments.GapFrom"] = owedFrom,
            ["Treatments.GapTo"] = from,
            ["DeviceStatus"] = from,
            ["Activity"] = from,
        }, "nothing is stored of the last two, so they owe the whole history");

        store.Watermark = Now.UtcDateTime.AddMinutes(-5);
        var asked = new List<string>();
        var next = new FakeHttpHandler(request =>
        {
            asked.Add(Uri.UnescapeDataString(request.RequestUri!.ToString()));
            return FakeHttpHandler.Json("[]");
        });
        (await Service(next, store).SyncDataAsync(Config(), CancellationToken.None)).Success.Should().BeTrue();

        asked.Should().Contain(url => url.Contains("/entries.json") && url.Contains($"[$gte]={owedFrom.ToMills()}")
            && url.Contains($"[$lte]={from.ToMills()}"));
        asked.Should().Contain(url => url.Contains("/treatments.json") && url.Contains($"[$gte]={owedFrom.AddDays(-1):yyyy-MM-dd}"));
        state.Resume.Keys.Should().NotContain(key => key.Contains(".Gap"));
    }

    /// <summary>An exercise among the treatments moves the activity point, so a range of treatments alone owes the activity.</summary>
    [Theory]
    [InlineData(SyncDataType.CarbIntake, true, true)]
    [InlineData(SyncDataType.CarbIntake, false, false)]
    [InlineData(SyncDataType.Glucose, true, false)]
    public async Task A_range_of_treatments_alone_owes_the_activity_up_to_its_end(SyncDataType type, bool activityOn, bool owes)
    {
        var store = new StoringConnectorPublisher();
        var config = Config();
        config.SyncActivity = activityOn;

        await Service(Source(), store).SyncDataAsync(
            new SyncRequest { From = Now.UtcDateTime.AddDays(-2), To = Now.UtcDateTime, DataTypes = [type] },
            config, CancellationToken.None);

        var marks = ((InMemoryConnectorStateStore)store.State).Resume;
        marks.ContainsKey("Activity").Should().Be(owes);
        if (owes)
            marks["Activity"].Should().Be(Now.UtcDateTime);
    }

    /// <summary>
    /// After a first run, an uploader whose clock ran ahead sends an entry and a treatment dated 40
    /// days out. The catch-up fetch has no upper bound, so both are published, but both families'
    /// reach marks stay on the newest record dated before now, and the next run starts below now
    /// instead of 40 days ahead.
    /// </summary>
    [Fact]
    public async Task Records_dated_ahead_leave_the_glucose_and_treatment_reach_marks_below_now()
    {
        var store = new StoringConnectorPublisher();
        var state = (InMemoryConnectorStateStore)store.State;
        (await Service(Source(), store).SyncDataAsync(Config(), CancellationToken.None)).Success.Should().BeTrue();

        var entriesBefore = store.Offered[nameof(Entry)];
        var ahead = Now.AddDays(40);
        var entries = Entries.TrimEnd().TrimEnd(']') + $$"""
            ,{"_id":"e3","type":"sgv","sgv":130,"date":{{ahead.ToUnixTimeMilliseconds()}},"dateString":"{{ahead.UtcDateTime:o}}"}]
            """;
        var treatments = Treatments.TrimEnd().TrimEnd(']') + $$"""
            ,{"_id":"t3","syncIdentifier":"loop-t3","enteredBy":"Loop","eventType":"Carb Correction","carbs":10,"created_at":"{{ahead.UtcDateTime:o}}"}]
            """;
        var aheadSource = new FakeHttpHandler(_ => FakeHttpHandler.Json("[]"))
            .On("/api/v1/treatments.json", _ => FakeHttpHandler.Json(treatments))
            .On("/api/v1/entries.json", _ => FakeHttpHandler.Json(entries));

        (await Service(aheadSource, store).SyncDataAsync(Config(), CancellationToken.None)).Success.Should().BeTrue();

        (store.Offered[nameof(Entry)] - entriesBefore).Should().Be(3, "the entry dated ahead is published with the two before it");
        store.Stored.Keys.Should().Contain((nameof(Treatment), "loop-t3"));
        state.Resume["Glucose.Through"].Should().Be(Now.UtcDateTime.AddMinutes(-5));
        state.Resume["Treatments.Through"].Should().Be(Now.UtcDateTime.AddMinutes(-30));
    }

    [Fact]
    public async Task A_reset_whose_sign_in_is_refused_leaves_the_state_exactly_as_it_was()
    {
        var store = new StoringConnectorPublisher();
        var state = (InMemoryConnectorStateStore)store.State;
        state.Resume["Treatments"] = Now.UtcDateTime.AddYears(-2);
        state.Resume["Treatments.Through"] = Now.UtcDateTime.AddHours(-1);
        state.Resume["TreatmentsFullReconcile"] = Now.UtcDateTime.AddMinutes(-20);
        state.Resume["Glucose.Through"] = Now.UtcDateTime.AddHours(-1);
        state.Vendor["kept"] = System.Text.Json.Nodes.JsonNode.Parse("""{"at":1}""")!;
        var resumeBefore = new Dictionary<string, DateTime>(state.Resume);
        var vendorBefore = state.Vendor.ToDictionary(v => v.Key, v => v.Value.ToJsonString());
        var refusing = new FakeHttpHandler(_ => FakeHttpHandler.Status(System.Net.HttpStatusCode.Unauthorized));

        var result = await Service(refusing, store).SyncDataAsync(
            SyncRequest.Reset(null, Now.UtcDateTime, null), Config(), CancellationToken.None);

        result.Success.Should().BeFalse("the sign-in was refused");
        state.Resume.Should().BeEquivalentTo(resumeBefore);
        state.Vendor.ToDictionary(v => v.Key, v => v.Value.ToJsonString()).Should().BeEquivalentTo(vendorBefore);
        store.Offered.Should().BeEmpty();
    }
}
