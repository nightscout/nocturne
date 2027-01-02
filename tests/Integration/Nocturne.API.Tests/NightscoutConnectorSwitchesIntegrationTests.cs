using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Gluroo.Configurations;
using Nocturne.Connectors.Gluroo.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The Nightscout connector and the Gluroo connector, which is built on it, publish into the real store only the
/// records of a treatment whose switch is on. A record whose switch is off stays as it is stored, whatever the source
/// does to its treatment.
/// </summary>
[Collection(ApiIntegrationShards.Fourteen)]
[Trait("Category", "Integration")]
public class NightscoutConnectorSwitchesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Url = "https://nightscout.example.com";
    private const string Secret = "integration-secret-0001";

    private readonly FakeNightscoutTreatments _upstream = new("15.0.8");
    private readonly InMemoryConnectorStateStore _state = new();
    private readonly RecordLookups _lookups = new();

    private static readonly SyncDataType[] Switches =
    [
        SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.ManualBG, SyncDataType.Notes,
        SyncDataType.BolusCalculations, SyncDataType.DeviceEvents, SyncDataType.Profiles,
    ];

    private static readonly SyncDataType[] GlurooSwitches =
        [SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.ManualBG, SyncDataType.Notes, SyncDataType.Profiles];

    private AsyncServiceScope OpenScope() => TenantJobScope.Open(
        Fixture.Services,
        new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
        "test:nightscout-switches");

    private static void Switch(BaseConnectorConfiguration config, IReadOnlyCollection<SyncDataType> on)
    {
        config.SyncBoluses = on.Contains(SyncDataType.Boluses);
        config.SyncCarbIntake = on.Contains(SyncDataType.CarbIntake);
        config.SyncManualBG = on.Contains(SyncDataType.ManualBG);
        config.SyncNotes = on.Contains(SyncDataType.Notes);
        config.SyncBolusCalculations = on.Contains(SyncDataType.BolusCalculations);
        config.SyncDeviceEvents = on.Contains(SyncDataType.DeviceEvents);
        config.SyncProfiles = on.Contains(SyncDataType.Profiles);
    }

    private static SyncDataType[] AllBut(params SyncDataType[] off) => [.. Switches.Except(off)];

    private Task<SyncResult> SyncAsync(params SyncDataType[] on) => SyncAsync(new SyncRequest(), on);

    private async Task<SyncResult> SyncAsync(SyncRequest request, SyncDataType[] on, bool gluroo = false)
    {
        await using var scope = OpenScope();
        var store = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>();
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(store.Glucose);
        publisher.Setup(p => p.Treatments).Returns(store.Treatments);
        publisher.Setup(p => p.Device).Returns(store.Device);
        publisher.Setup(p => p.Metadata).Returns(store.Metadata);
        publisher.Setup(p => p.State).Returns(_state);

        var result = gluroo
            ? await new GlurooConnectorService(
                new HttpClient(_upstream), Mock.Of<IConnectorServerResolver<GlurooConnectorConfiguration>>(),
                NullLogger<GlurooConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(), Registration<GlurooConnectorConfiguration>(),
                _lookups, SettableTenantAccessor.Resolved(), TimeProvider.System, publisher.Object)
                .SyncDataAsync(request, Config<GlurooConnectorConfiguration>(on), CancellationToken.None)
            : await new NightscoutConnectorService(
                new HttpClient(_upstream), Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
                NullLogger<NightscoutConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(), Registration<NightscoutConnectorConfiguration>(),
                _lookups, SettableTenantAccessor.Resolved(), TimeProvider.System, publisher.Object)
                .SyncDataAsync(request, Config<NightscoutConnectorConfiguration>(on), CancellationToken.None);
        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        return result;
    }

    private static TConfig Config<TConfig>(SyncDataType[] on) where TConfig : BaseConnectorConfiguration, new()
    {
        var config = new TConfig();
        if (config is NightscoutConnectorConfiguration source)
            (source.Url, source.ApiSecret) = (Url, Secret);
        Switch(config, on);
        return config;
    }

    private static IConnectorRegistration<TConfig> Registration<TConfig>() where TConfig : BaseConnectorConfiguration, new()
    {
        var registration = new Mock<IConnectorRegistration<TConfig>>();
        registration.Setup(r => r.Defaults).Returns(new TConfig());
        return registration.Object;
    }

    private string Add(TimeSpan ago, Action<JsonObject> fill)
    {
        var id = MongoObjectId.NewObjectId();
        _upstream.Add(id, DateTimeOffset.UtcNow - ago, fill);
        return id;
    }

    private static readonly TimeSpan Recent = TimeSpan.FromHours(3);

    private static void Meal(JsonObject t)
    {
        t["eventType"] = "Meal Bolus";
        t["insulin"] = 2;
        t["carbs"] = 30;
        t["notes"] = "a note";
    }

    private string AddMeal(TimeSpan? ago = null) => Add(ago ?? Recent, Meal);

    /// <summary>The live records stored under <paramref name="id"/>, by kind, each with its amount when it has one.</summary>
    private async Task<Dictionary<string, double?>> StoredAsync(string id)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var stored = new Dictionary<string, double?>();
        foreach (var row in await db.Boluses.AsNoTracking().Where(r => r.LegacyId == id).ToListAsync())
            stored.Add(nameof(Bolus), row.Insulin);
        foreach (var row in await db.CarbIntakes.AsNoTracking().Where(r => r.LegacyId == id).ToListAsync())
            stored.Add(nameof(CarbIntake), row.Carbs);
        foreach (var row in await db.BGChecks.AsNoTracking().Where(r => r.LegacyId == id).ToListAsync())
            stored.Add(nameof(BGCheck), row.Glucose);
        foreach (var row in await db.TempBasals.AsNoTracking().Where(r => r.LegacyId == id).ToListAsync())
            stored.Add(nameof(TempBasal), row.ExtendedBolusRate ?? row.Rate);
        if (await db.Notes.AnyAsync(r => r.LegacyId == id))
            stored.Add(nameof(Note), null);
        if (await db.BolusCalculations.AnyAsync(r => r.LegacyId == id))
            stored.Add(nameof(BolusCalculation), null);
        if (await db.DeviceEvents.AnyAsync(r => r.LegacyId == id))
            stored.Add(nameof(DeviceEvent), null);
        if (await db.ProfileActivations.AnyAsync(r => r.LegacyId == id))
            stored.Add(nameof(ProfileActivation), null);
        if (await db.StateSpans.AnyAsync(r => r.LegacyId == id))
            stored.Add(nameof(StateSpan), null);
        return stored;
    }

    /// <summary>A treatment of each kind, and mixed ones, each with the switch its parts go by.</summary>
    private static readonly (string Name, Action<JsonObject> Fill, (string Record, SyncDataType? Switch)[] Parts)[] Served =
    [
        ("bolus", t => (t["eventType"], t["insulin"]) = ("Correction Bolus", 1.5), [(nameof(Bolus), SyncDataType.Boluses)]),
        ("carbs", t => (t["eventType"], t["carbs"]) = ("Carb Correction", 12), [(nameof(CarbIntake), SyncDataType.CarbIntake)]),
        ("meal with a note", Meal,
            [(nameof(Bolus), SyncDataType.Boluses), (nameof(CarbIntake), SyncDataType.CarbIntake), (nameof(Note), SyncDataType.Notes)]),
        ("bg check", t => (t["eventType"], t["glucose"], t["glucoseType"], t["units"]) = ("BG Check", 110, "Finger", "mg/dl"),
            [(nameof(BGCheck), SyncDataType.ManualBG)]),
        ("bg check with a meal", t =>
            {
                (t["eventType"], t["glucose"], t["glucoseType"], t["units"]) = ("BG Check", 110, "Finger", "mg/dl");
                (t["insulin"], t["carbs"]) = (1, 20);
            },
            [(nameof(BGCheck), SyncDataType.ManualBG), (nameof(Bolus), SyncDataType.Boluses), (nameof(CarbIntake), SyncDataType.CarbIntake)]),
        ("note", t => (t["eventType"], t["notes"]) = ("Note", "a note"), [(nameof(Note), SyncDataType.Notes)]),
        ("wizard", t => (t["eventType"], t["insulin"], t["carbs"], t["bg"]) = ("Bolus Wizard", 3, 25, 140),
            [
                (nameof(BolusCalculation), SyncDataType.BolusCalculations), (nameof(Bolus), SyncDataType.Boluses),
                (nameof(CarbIntake), SyncDataType.CarbIntake),
            ]),
        ("wizard with carbs alone", t => (t["eventType"], t["carbs"]) = ("Bolus Wizard", 40), [(nameof(BolusCalculation), SyncDataType.BolusCalculations)]),
        ("site change with a dose", t => (t["eventType"], t["insulin"], t["carbs"]) = ("Site Change", 0.5, 5),
            [
                (nameof(DeviceEvent), SyncDataType.DeviceEvents), (nameof(Bolus), SyncDataType.Boluses),
                (nameof(CarbIntake), SyncDataType.CarbIntake),
            ]),
        ("temp basal", t => (t["eventType"], t["absolute"], t["duration"]) = ("Temp Basal", 1.2, 30), [(nameof(TempBasal), SyncDataType.Boluses)]),
        ("combo bolus", t => (t["eventType"], t["insulin"], t["enteredinsulin"], t["duration"], t["splitNow"], t["splitExt"], t["relative"]) =
                ("Combo Bolus", 1, 3, 60, 33, 67, 2),
            [(nameof(TempBasal), SyncDataType.Boluses), (nameof(Bolus), SyncDataType.Boluses)]),
        ("profile switch", t => (t["eventType"], t["profile"], t["duration"]) = ("Profile Switch", "Day", 0), [(nameof(ProfileActivation), SyncDataType.Profiles)]),
        ("temporary target", t => (t["eventType"], t["targetBottom"], t["targetTop"], t["duration"]) = ("Temporary Target", 120, 120, 30),
            [(nameof(StateSpan), null)]),
    ];

    public static TheoryData<bool, SyncDataType, bool> EachSwitch()
    {
        var data = new TheoryData<bool, SyncDataType, bool>();
        foreach (var gluroo in new[] { false, true })
        {
            foreach (var type in gluroo ? GlurooSwitches : Switches)
            {
                data.Add(gluroo, type, false);
                // Profiles alone reads no treatment.
                if (type != SyncDataType.Profiles)
                    data.Add(gluroo, type, true);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EachSwitch))]
    public async Task A_sync_stores_only_the_records_whose_switch_is_on(bool gluroo, SyncDataType type, bool alone)
    {
        SyncDataType[] own = gluroo ? GlurooSwitches : Switches;
        SyncDataType[] on = alone ? [type] : [.. own.Except([type])];
        var ids = Served.Select((served, i) => Add(TimeSpan.FromMinutes(20 * (i + 1)), served.Fill)).ToList();

        var result = await SyncAsync(new SyncRequest(), on, gluroo);

        for (var i = 0; i < Served.Length; i++)
        {
            if (Served[i].Name == "wizard with carbs alone" && own.Contains(SyncDataType.BolusCalculations) && !on.Contains(SyncDataType.BolusCalculations))
            {
                (await StoredAsync(ids[i])).Keys.Should().BeEquivalentTo(
                    on.Contains(SyncDataType.CarbIntake) ? [nameof(CarbIntake)] : Array.Empty<string>(), "the carbs are not lost with their calculation");
                continue;
            }

            (await StoredAsync(ids[i])).Keys.Should().BeEquivalentTo(
                Served[i].Parts.Where(part => part.Switch is not { } by || !own.Contains(by) || on.Contains(by)).Select(part => part.Record),
                "{0}", Served[i].Name);
        }

        result.ItemsSynced.Keys.Intersect(Switches.Except([SyncDataType.Profiles])).Should()
            .BeEquivalentTo(on.Except([SyncDataType.Profiles]), "the figures name only what is on");
        foreach (var counted in on.Except([SyncDataType.Profiles]))
        {
            var wizardCarbs = counted == SyncDataType.CarbIntake && own.Contains(SyncDataType.BolusCalculations) && !on.Contains(SyncDataType.BolusCalculations) ? 1 : 0;
            result.ItemsSynced[counted].Should().Be(Served.SelectMany(served => served.Parts).Count(part => part.Switch == counted) + wizardCarbs);
        }
    }

    public static TheoryData<string> WaysIn() => new() { "sync", "range", "named", "named range", "reset" };

    [Theory]
    [MemberData(nameof(WaysIn))]
    public async Task Every_way_in_stores_only_what_is_on(string way)
    {
        var id = AddMeal();
        DateTime? from = way.EndsWith("range", StringComparison.Ordinal) ? DateTime.UtcNow.AddDays(-1) : null;
        List<SyncDataType> named = way.StartsWith("named", StringComparison.Ordinal) ? [SyncDataType.CarbIntake, SyncDataType.Boluses] : [];
        var request = way == "reset"
            ? SyncRequest.Reset(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, null)
            : new SyncRequest { From = from, To = from is null ? null : DateTime.UtcNow, DataTypes = named };

        await SyncAsync(request, AllBut(SyncDataType.Boluses));

        (await StoredAsync(id)).Keys.Should().BeEquivalentTo(
            named.Count > 0 ? [nameof(CarbIntake)] : new[] { nameof(CarbIntake), nameof(Note) });
    }

    /// <summary>What a sync by hand leaves out of a treatment that came since the last one is stored by the next sync.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_a_sync_by_hand_was_not_asked_for_comes_with_the_next_sync(bool isRange)
    {
        var before = AddMeal(TimeSpan.FromDays(5));
        await SyncAsync(Switches);
        var id = AddMeal();

        await SyncAsync(
            new SyncRequest
            {
                From = isRange ? DateTime.UtcNow.AddDays(-9) : null,
                To = isRange ? DateTime.UtcNow : null,
                DataTypes = [SyncDataType.CarbIntake],
            },
            Switches);
        (await StoredAsync(id)).Should().BeEquivalentTo(new Dictionary<string, double?> { [nameof(CarbIntake)] = 30 });

        await SyncAsync(Switches);
        (await StoredAsync(id)).Keys.Should().BeEquivalentTo(nameof(Bolus), nameof(CarbIntake), nameof(Note));
        (await StoredAsync(before)).Keys.Should().BeEquivalentTo(nameof(Bolus), nameof(CarbIntake), nameof(Note));
    }

    public static TheoryData<string, SyncDataType> SourceChanges()
    {
        var data = new TheoryData<string, SyncDataType>();
        foreach (var type in new[] { SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.Notes })
        {
            foreach (var change in new[] { "nothing", "amounts", "part removed", "deleted", "invalid", "retyped", "sent again" })
                data.Add(change, type);
        }

        return data;
    }

    /// <summary>A record stored before its switch was turned off stays as it was, and the others follow the source.</summary>
    [Theory]
    [MemberData(nameof(SourceChanges))]
    public async Task A_stored_record_stays_as_it_is_while_its_switch_is_off(string change, SyncDataType off)
    {
        var id = AddMeal();
        Add(TimeSpan.FromMinutes(5), t => (t["eventType"], t["glucose"]) = ("BG Check", 100));
        await SyncAsync(Switches);
        var (record, field) = off switch
        {
            SyncDataType.Boluses => (nameof(Bolus), "insulin"),
            SyncDataType.CarbIntake => (nameof(CarbIntake), "carbs"),
            _ => (nameof(Note), "notes"),
        };
        var before = await StoredAsync(id);
        before.Should().HaveCount(3);

        var others = before.Where(row => row.Key != record).ToDictionary();
        string? again = null;
        switch (change)
        {
            case "amounts":
                _upstream.Edit(id, t => (t["insulin"], t["carbs"], t["notes"]) = (5, 45, "another note"));
                others = others.ToDictionary(row => row.Key, row => row.Key switch
                {
                    nameof(Bolus) => 5,
                    nameof(CarbIntake) => 45,
                    _ => row.Value,
                });
                break;
            case "part removed":
                _upstream.Edit(id, t => t.Remove(field));
                break;
            case "deleted":
                _upstream.Remove(id);
                others = [];
                break;
            case "invalid":
                _upstream.Edit(id, t => t["isValid"] = false);
                others = [];
                break;
            case "retyped":
                _upstream.Edit(id, t =>
                {
                    t["eventType"] = "Site Change";
                    foreach (var gone in new[] { "insulin", "carbs", "notes" })
                        t.Remove(gone);
                });
                others = new() { [nameof(DeviceEvent)] = null };
                break;
            case "sent again":
                _upstream.Remove(id);
                again = Add(Recent, t =>
                {
                    Meal(t);
                    t["insulin"] = 4;
                });
                others = [];
                break;
        }

        for (var sync = 0; sync < 3; sync++)
        {
            // Each sync reads the whole window, as the hourly one does.
            _state.Resume.Remove("TreatmentsFullReconcile");
            await SyncAsync(AllBut(off));
        }

        var after = await StoredAsync(id);
        after.Should().Contain(record, before[record]);
        others.Add(record, before[record]);
        after.Should().BeEquivalentTo(others);
        if (again is not null)
            (await StoredAsync(again)).Keys.Should().NotContain(record).And.HaveCount(2);
    }

    /// <summary>A treatment of which one record stays as it is, is not written again by every sync.</summary>
    [Fact]
    public async Task An_edited_treatment_is_written_once_while_a_switch_is_off()
    {
        var id = AddMeal();
        Add(TimeSpan.FromMinutes(5), t => (t["eventType"], t["glucose"]) = ("BG Check", 100));
        await SyncAsync(Switches);
        _upstream.Edit(id, t => (t["insulin"], t["carbs"]) = (5, 45));

        (await SyncAsync(AllBut(SyncDataType.Boluses))).ItemsSynced[SyncDataType.CarbIntake].Should().Be(1);
        (await SyncAsync(AllBut(SyncDataType.Boluses))).ItemsSynced[SyncDataType.CarbIntake].Should().Be(0);
    }

    /// <summary>What came while the switch was off comes in, and what a person changed meanwhile in the rest stays.</summary>
    [Theory]
    [InlineData(SyncDataType.Boluses, nameof(Bolus), true)]
    [InlineData(SyncDataType.CarbIntake, nameof(CarbIntake), true)]
    [InlineData(SyncDataType.Notes, nameof(Note), true)]
    [InlineData(SyncDataType.Boluses, nameof(Bolus), false)]
    [InlineData(SyncDataType.CarbIntake, nameof(CarbIntake), false)]
    [InlineData(SyncDataType.Notes, nameof(Note), false)]
    public async Task A_switch_that_is_turned_on_again_brings_what_came_meanwhile(SyncDataType type, string record, bool fromTheStart)
    {
        if (!fromTheStart)
        {
            AddMeal(TimeSpan.FromDays(20));
            await SyncAsync(Switches);
        }

        var old = AddMeal(TimeSpan.FromDays(10));
        var recent = AddMeal();
        if (!fromTheStart)
            _upstream.Remove(old);
        await SyncAsync(AllBut(type));
        (await StoredAsync(recent)).Keys.Should().NotContain(record).And.HaveCount(2);
        await SyncAsync(AllBut(type));

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            await db.CarbIntakes.Where(c => c.LegacyId == recent).ExecuteUpdateAsync(c => c.SetProperty(x => x.Carbs, 33));
            await db.Boluses.Where(b => b.LegacyId == recent).ExecuteUpdateAsync(b => b.SetProperty(x => x.Insulin, 2.5));
        }

        await SyncAsync(Switches);

        (await StoredAsync(recent)).Should().BeEquivalentTo(new Dictionary<string, double?>
        {
            [nameof(Bolus)] = type == SyncDataType.Boluses ? 2 : 2.5,
            [nameof(CarbIntake)] = type == SyncDataType.CarbIntake ? 30 : 33,
            [nameof(Note)] = null,
        });
        if (fromTheStart)
            (await StoredAsync(old)).Should().HaveCount(3);
        _state.Resume.Keys.Should().NotContain(key => key.Contains(type.ToString()), "nothing is owed any more");
    }

    /// <summary>
    /// The source changed the treatment while the switch was off, in place or by deleting it and sending it again. Once the
    /// switch is on, the source's dose is the only one.
    /// </summary>
    [Theory]
    [InlineData("in place")]
    [InlineData("sent again")]
    [InlineData("deleted")]
    [InlineData("taken out")]
    public async Task A_dose_changed_while_its_switch_was_off_is_followed_once_it_is_on(string change)
    {
        var id = AddMeal(TimeSpan.FromHours(20));
        Add(TimeSpan.FromMinutes(30), t => (t["eventType"], t["glucose"]) = ("BG Check", 100));
        await SyncAsync(Switches);
        var on = AllBut(SyncDataType.Boluses);
        await SyncAsync(on);
        switch (change)
        {
            case "in place":
                _upstream.Edit(id, t => t["insulin"] = 4);
                break;
            case "taken out":
                _upstream.Edit(id, t => t.Remove("insulin"));
                break;
            default:
                _upstream.Remove(id);
                break;
        }

        if (change == "sent again")
            Add(TimeSpan.FromHours(20), t =>
            {
                Meal(t);
                t["insulin"] = 4;
            });
        await SyncAsync(on);
        // The sync that turns it on again is no hourly one.
        _state.Resume["TreatmentsFullReconcile"] = DateTime.UtcNow;
        await SyncAsync(Switches);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Boluses.Select(b => b.Insulin).ToListAsync()).Should().Equal(change is "deleted" or "taken out" ? [] : new[] { 4.0 });
    }

    /// <summary>As above for a treatment Nocturne sent, whose documents a pull otherwise knows as its own.</summary>
    [Theory]
    [InlineData(4.0)]
    [InlineData(null)]
    public async Task A_dose_sent_from_here_and_changed_there_is_followed_once_its_switch_is_on(double? insulin)
    {
        var on = AllBut(SyncDataType.Boluses);
        var id = MongoObjectId.NewObjectId();
        await WithWriteBackAsync(Switches, service => service.CreateTreatmentsAsync([new Treatment
        {
            Id = id, EventType = "Meal Bolus", Insulin = 5, Carbs = 30, CreatedAt = DateTime.UtcNow.AddHours(-2).ToString("o"),
        }]));
        Add(TimeSpan.FromMinutes(5), t => (t["eventType"], t["glucose"]) = ("BG Check", 100));
        await SyncAsync(on);
        var document = _upstream.Documents.Single(d => (string?)d.Document["eventType"] == "Meal Bolus").Document;
        if (insulin is { } units)
            document["insulin"] = units;
        else
            document.Remove("insulin");

        (await SyncAsync(on)).ItemsSynced[SyncDataType.CarbIntake].Should().Be(1);
        (await SyncAsync(on)).ItemsSynced[SyncDataType.CarbIntake].Should().Be(0, "it is written once");
        (await StoredAsync(id)).Should().Contain(nameof(Bolus), 5);

        await WithWriteBackAsync(on, service => service.PatchTreatmentAsync(id, Patch("""{"carbs":40}""")));
        ((double?)_upstream.Documents.Single(d => (string?)d.Document["eventType"] != "BG Check").Document["insulin"]).Should().Be(insulin, "the old dose does not go back");

        await SyncAsync(Switches);
        (await StoredAsync(id)).GetValueOrDefault(nameof(Bolus)).Should().Be(insulin);
    }

    /// <summary>Edits of the part that is on are followed one after another, also back to an amount it had before.</summary>
    [Fact]
    public async Task Edits_there_of_a_meal_sent_from_here_are_followed_in_turn_while_a_switch_is_off()
    {
        var on = AllBut(SyncDataType.Boluses);
        var id = MongoObjectId.NewObjectId();
        await WithWriteBackAsync(Switches, service => service.CreateTreatmentsAsync([new Treatment
        {
            Id = id, EventType = "Meal Bolus", Insulin = 5, Carbs = 30, CreatedAt = DateTime.UtcNow.AddHours(-2).ToString("o"),
        }]));
        Add(TimeSpan.FromMinutes(5), t => (t["eventType"], t["glucose"]) = ("BG Check", 100));
        await SyncAsync(on);
        var document = _upstream.Documents.Single(d => (string?)d.Document["eventType"] == "Meal Bolus").Document;

        foreach (var carbs in new[] { 45.0, 50, 45, 30 })
        {
            document["carbs"] = carbs;
            await ForgetEarlierSendsAsync(id);
            await SyncAsync(on);
            await SyncAsync(on);
            (await StoredAsync(id)).Should().BeEquivalentTo(new Dictionary<string, double?> { [nameof(Bolus)] = 5, [nameof(CarbIntake)] = carbs });
        }

        document["insulin"] = 7;
        await SyncAsync(on);
        await SyncAsync(Switches);
        (await StoredAsync(id)).Should().BeEquivalentTo(new Dictionary<string, double?> { [nameof(Bolus)] = 7, [nameof(CarbIntake)] = 30 });
    }

    /// <summary>What Nocturne sent and the source did not change is no edit, also when its only record is of a type that is off.</summary>
    [Fact]
    public async Task A_bolus_sent_from_here_is_not_written_by_each_sync_while_its_switch_is_off()
    {
        await WithWriteBackAsync(Switches, service => service.CreateTreatmentsAsync([new Treatment
        {
            Id = MongoObjectId.NewObjectId(), EventType = "Correction Bolus", Insulin = 5, CreatedAt = DateTime.UtcNow.AddHours(-2).ToString("o"),
        }]));
        Add(TimeSpan.FromMinutes(5), t => (t["eventType"], t["glucose"]) = ("BG Check", 100));
        await SyncAsync(AllBut(SyncDataType.Boluses));

        await using var scope = OpenScope();
        using var off = SwitchedOffRecords.Open(new HashSet<Type> { typeof(Bolus), typeof(TempBasal) });
        using var pull = NightscoutPull.Begin();
        var read = JsonSerializer.Deserialize<Treatment>(
            _upstream.Documents.First(d => (string?)d.Document["eventType"] == "Correction Bolus").Document.ToJsonString(), UpstreamIdentityJson.ReadOptions)!;
        var selected = await scope.ServiceProvider.GetRequiredService<ITreatmentService>()
            .SelectForRepublishAsync(DataSources.NightscoutConnector, [read], CancellationToken.None);

        selected.Count.Should().Be(0);
    }

    /// <summary>The wait ends after a day without an answer, and the doses of the gap come in all the same.</summary>
    [Fact]
    public async Task The_wait_for_an_answer_ends_after_a_day()
    {
        var id = AddMeal(TimeSpan.FromHours(20));
        Add(TimeSpan.FromMinutes(30), t => (t["eventType"], t["glucose"]) = ("BG Check", 100));
        await SyncAsync(Switches);
        await SyncAsync(AllBut(SyncDataType.Boluses));
        _upstream.Remove(id);
        // Below what an ordinary sync reads again.
        var later = Add(TimeSpan.FromHours(18), t => (t["eventType"], t["insulin"]) = ("Correction Bolus", 4));
        await SyncAsync(AllBut(SyncDataType.Boluses));
        _state.Resume["TreatmentsFullReconcile"] = DateTime.UtcNow;
        _upstream.FailsWithBadGateway = query => query.Contains(id, StringComparison.Ordinal);
        await SyncAsync(Switches);
        (await StoredAsync(later)).Should().BeEmpty();

        _state.Resume["TreatmentsFullReconcile.Wait.Boluses"] = DateTime.UtcNow.AddHours(-25);
        await SyncAsync(Switches);

        (await StoredAsync(later)).Should().Contain(nameof(Bolus), 4);
        _state.Resume.Keys.Should().NotContain(key => key.Contains("Wait"));
    }

    /// <summary>Drops the sends of the carbs that read as an echo for an hour, as if it had passed.</summary>
    private async Task ForgetEarlierSendsAsync(string id)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var row = await db.CarbIntakes.SingleAsync(c => c.LegacyId == id);
        row.WriteBackSentFingerprint = WriteBackFingerprint.Accepted(
            null, WriteBackFingerprint.Sends(row.WriteBackSentFingerprint!).First(), DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
    }

    /// <summary>The source does not answer the searches by id at first: the dose sent again waits rather than count twice.</summary>
    [Fact]
    public async Task A_dose_sent_again_waits_until_the_source_says_what_became_of_the_old_one()
    {
        var id = AddMeal(TimeSpan.FromHours(20));
        Add(TimeSpan.FromMinutes(30), t => (t["eventType"], t["glucose"]) = ("BG Check", 100));
        await SyncAsync(Switches);
        await SyncAsync(AllBut(SyncDataType.Boluses));
        _upstream.Remove(id);
        var again = Add(TimeSpan.FromHours(20), t => (t["eventType"], t["insulin"]) = ("Correction Bolus", 4));
        _state.Resume["TreatmentsFullReconcile"] = DateTime.UtcNow;

        _upstream.FailsWithBadGateway = query => query.Contains(id, StringComparison.Ordinal);
        await SyncAsync(Switches);
        (await StoredAsync(again)).Should().BeEmpty();
        (await StoredAsync(id)).Should().ContainKey(nameof(Bolus));

        _upstream.FailsWithBadGateway = null;
        await SyncAsync(Switches);
        (await StoredAsync(again)).Should().Contain(nameof(Bolus), 4);
        (await StoredAsync(id)).Should().NotContainKey(nameof(Bolus));
        _state.Resume.Keys.Should().NotContain(key => key.Contains("Wait"));
    }

    [Fact]
    public async Task A_temporary_target_keeps_the_end_it_has_when_a_switch_is_turned_on_again()
    {
        var id = Add(Recent, t => (t["eventType"], t["targetBottom"], t["targetTop"], t["duration"]) = ("Temporary Target", 120, 120, 90));
        AddMeal(TimeSpan.FromMinutes(5));
        await SyncAsync(AllBut(SyncDataType.Boluses));
        DateTime ended;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            ended = (await db.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == id)).StartTimestamp.AddMinutes(10);
            await db.StateSpans.Where(s => s.LegacyId == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.EndTimestamp, ended));
        }

        await SyncAsync(Switches);

        await using var read = Fixture.CreateDbContext(Fixture.TenantId);
        (await read.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == id)).EndTimestamp.Should().Be(ended);
    }

    private Task WithWriteBackAsync(SyncDataType[] on, Func<ITreatmentService, Task> act) =>
        WithSinkAsync(on, (sink, services) => act(ActivatorUtilities.CreateInstance<TreatmentService>(
            services, (IDataEventSink<Treatment>)sink, (ITreatmentUpstreamDeletion)sink)));

    private async Task WithSinkAsync(SyncDataType[] on, Func<NightscoutTreatmentWriteBackSink, IServiceProvider, Task> act)
    {
        await using var scope = OpenScope();
        var config = Config<NightscoutConnectorConfiguration>(on);
        (config.WriteBackEnabled, config.WriteBackBatchSize) = (true, 50);
        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader.Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>())).ReturnsAsync(config);
        await act(
            new NightscoutTreatmentWriteBackSink(
                new HttpClient(_upstream, disposeHandler: false), loader.Object, new NightscoutCircuitBreaker(TimeProvider.System),
                Mock.Of<ITenantAccessor>(), scope.ServiceProvider.GetRequiredService<IWriteBackSentRecords>(),
                NullLogger<NightscoutTreatmentWriteBackSink>.Instance),
            scope.ServiceProvider);
    }

    private JsonObject Document(string id) => _upstream.Documents.Single(d => d.Id == id).Document;

    private double Number(string id, string field) => double.Parse(Document(id)[field]!.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static JsonElement Patch(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    public static TheoryData<SyncDataType, string, string> PartlyHeld() => new()
    {
        { SyncDataType.Boluses, "meal with a note", """{"carbs":40}""" },
        { SyncDataType.CarbIntake, "meal with a note", """{"insulin":3}""" },
        { SyncDataType.Notes, "meal with a note", """{"carbs":40}""" },
        { SyncDataType.Boluses, "wizard", """{"carbs":40}""" },
        { SyncDataType.BolusCalculations, "wizard", """{"carbs":40}""" },
        { SyncDataType.CarbIntake, "wizard", """{"insulin":4}""" },
        { SyncDataType.ManualBG, "bg check with a meal", """{"carbs":40}""" },
        { SyncDataType.Boluses, "bg check with a meal", """{"carbs":40}""" },
        { SyncDataType.DeviceEvents, "site change with a dose", """{"carbs":40}""" },
        { SyncDataType.Boluses, "site change with a dose", """{"carbs":40}""" },
    };

    /// <summary>
    /// Nocturne knows only a part of the treatment, so a change and a delete of that part stay here and the source keeps
    /// its document whole, also once the switch is on again and the other part has not come in.
    /// </summary>
    [Theory]
    [MemberData(nameof(PartlyHeld))]
    public async Task A_treatment_stored_in_part_takes_nothing_away_at_the_source(SyncDataType off, string name, string patch)
    {
        var id = Add(Recent, Served.Single(served => served.Name == name).Fill);
        await SyncAsync(AllBut(off));
        var before = Document(id).ToJsonString();

        foreach (var on in new[] { AllBut(off), Switches })
        {
            await WithWriteBackAsync(on, service => service.PatchTreatmentAsync(id, Patch(patch)));
            _upstream.Documents.Should().ContainSingle();
            Document(id).ToJsonString().Should().Be(before);
        }

        await WithWriteBackAsync(AllBut(off), service => service.DeleteTreatmentAsync(id));
        _upstream.Documents.Should().ContainSingle();
        Document(id).ToJsonString().Should().Be(before);
    }

    /// <summary>
    /// The source changed the insulin while Nocturne did not read it, so the stored one is old: it must not go back with a
    /// change of another part. Unchanged, the change goes.
    /// </summary>
    [Theory]
    [InlineData(false, 2, 40)]
    [InlineData(true, 7, 30)]
    public async Task A_stored_dose_whose_switch_is_off_does_not_go_back_over_a_newer_one(bool changed, double insulin, double carbs)
    {
        var id = AddMeal();
        await SyncAsync(Switches);
        var on = AllBut(SyncDataType.Boluses);
        if (changed)
            _upstream.Edit(id, t => t["insulin"] = 7);
        await SyncAsync(on);

        await WithWriteBackAsync(on, service => service.PatchTreatmentAsync(id, Patch("""{"carbs":40}""")));

        Number(id, "insulin").Should().Be(insulin);
        Number(id, "carbs").Should().Be(carbs);
    }

    /// <summary>A record entered over v4 has no legacy id, and its document is under its own id.</summary>
    [Fact]
    public async Task A_bolus_without_a_legacy_id_is_deleted_upstream_with_another_switch_off()
    {
        var on = AllBut(SyncDataType.Notes);
        var at = DateTime.UtcNow.AddHours(-1);
        await WithSinkAsync(on, async (sink, services) =>
        {
            var boluses = services.GetRequiredService<IBolusRepository>();
            var bolus = await boluses.CreateAsync(new Bolus { Timestamp = at, Insulin = 2 }, WriteOrigin.Live);
            bolus.LegacyId.Should().BeNull();
            var sent = new Treatment
            {
                Id = bolus.Id.ToString(),
                RecordId = bolus.Id,
                EventType = "Correction Bolus",
                Insulin = 2,
                CreatedAt = at.ToString("o"),
                Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
            };
            await sink.OnCreatedAsync(sent);
            _upstream.Documents.Should().ContainSingle();

            await boluses.DeleteAsync(bolus.Id, WriteOrigin.Live);
            await sink.DeleteUpstreamAsync(sent, [new SentDocument(bolus.Id.ToString(), IsNocturnes: true)]);
        });

        _upstream.Documents.Should().BeEmpty();
    }

    /// <summary>The control: with every switch on, the same change goes upstream and a part a person took out goes there too.</summary>
    [Fact]
    public async Task A_treatment_stored_whole_is_still_sent_back()
    {
        var id = AddMeal();
        await SyncAsync(Switches);

        await WithWriteBackAsync(Switches, service => service.PatchTreatmentAsync(id, Patch("""{"carbs":40}""")));
        ((double)Document(id)["carbs"]!).Should().Be(40);
        ((double)Document(id)["insulin"]!).Should().Be(2);

        await WithWriteBackAsync(Switches, service => service.PatchTreatmentAsync(id, Patch("""{"insulin":null}""")));
        ((double?)Document(id)["insulin"] ?? 0).Should().Be(0);
        ((double)Document(id)["carbs"]!).Should().Be(40);
    }

    /// <summary>What was entered in Nocturne goes upstream whole, whichever switch of the pull is off.</summary>
    [Fact]
    public async Task A_treatment_entered_here_is_sent_changed_and_deleted_with_a_switch_off()
    {
        var on = AllBut(SyncDataType.Boluses);
        var id = MongoObjectId.NewObjectId();
        await WithWriteBackAsync(on, service => service.CreateTreatmentsAsync([new Treatment
        {
            Id = id, EventType = "Meal Bolus", Insulin = 2, Carbs = 30, CreatedAt = DateTime.UtcNow.AddHours(-1).ToString("o"),
        }]));
        _upstream.Documents.Should().ContainSingle();

        await WithWriteBackAsync(on, service => service.PatchTreatmentAsync(id, Patch("""{"insulin":3}""")));
        ((double)_upstream.Documents.Single().Document["insulin"]!).Should().Be(3);

        await WithWriteBackAsync(on, service => service.DeleteTreatmentAsync(id));
        _upstream.Documents.Should().BeEmpty();
    }

    /// <summary>The source added insulin to carbs entered in Nocturne, which Nocturne does not read.</summary>
    [Fact]
    public async Task Insulin_added_at_the_source_to_carbs_entered_here_stays_there()
    {
        var on = AllBut(SyncDataType.Boluses);
        var id = MongoObjectId.NewObjectId();
        await WithWriteBackAsync(on, service => service.CreateTreatmentsAsync([new Treatment
        {
            Id = id, EventType = "Carb Correction", Carbs = 30, CreatedAt = DateTime.UtcNow.AddHours(-1).ToString("o"),
        }]));
        var document = _upstream.Documents.Single().Document;
        document["insulin"] = 2;
        await SyncAsync(on);
        var before = document.ToJsonString();

        await WithWriteBackAsync(on, service => service.PatchTreatmentAsync(id, Patch("""{"carbs":40}""")));
        await WithWriteBackAsync(on, service => service.DeleteTreatmentAsync(id));

        _upstream.Documents.Should().ContainSingle().Which.Document.ToJsonString().Should().Be(before);
    }
}
