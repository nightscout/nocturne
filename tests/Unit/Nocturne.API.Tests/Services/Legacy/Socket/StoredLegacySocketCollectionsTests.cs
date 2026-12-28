using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Health;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

/// <summary>The collections upstream's socket writes with no dedup of their own.</summary>
[Trait("Category", "Unit")]
public class StoredLegacySocketCollectionsTests
{
    private static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    public static TheoryData<ILegacySocketCollection, string> Collections() => new()
    {
        {
            new EntrySocketCollection(
                Mock.Of<IEntryService>(),
                new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance)),
            "entries"
        },
        { new FoodSocketCollection(Mock.Of<IFoodService>(), Processing), "food" },
        { new ActivitySocketCollection(Mock.Of<IActivityService>(), Mock.Of<IActivityDecomposer>()), "activity" },
    };

    [Theory]
    [MemberData(nameof(Collections))]
    public void Each_collection_is_named_as_upstreams_socket_names_it(ILegacySocketCollection collection, string name)
    {
        collection.Name.Should().Be(name);
    }

    [Fact]
    public async Task A_food_is_stored_with_the_unit_and_glycemic_index_the_v1_endpoints_give_it()
    {
        var foods = new Mock<IFoodService>();
        var created = new List<Food>();
        foods
            .Setup(f => f.CreateFoodAsync(It.IsAny<IEnumerable<Food>>(), FoodWriteMode.Legacy, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Food> sent, FoodWriteMode _, CancellationToken _) =>
            {
                var batch = sent.ToList();
                created.AddRange(batch);
                return new BulkWrite<Food>(batch, 0);
            });

        await new FoodSocketCollection(foods.Object, Processing).AddAsync(
            JsonNode.Parse("""{"name":"Toast","carbs":15,"gi":7}""")!.AsObject(), CancellationToken.None);

        created.Should().ContainSingle().Which.Should().Match<Food>(food => food.Unit == "g" && food.Gi == 2);
    }

    [Fact]
    public async Task A_document_sent_with_an_id_that_names_nothing_is_stored_under_it()
    {
        var foods = new Mock<IFoodService>();
        var created = new List<Food>();
        foods
            .Setup(f => f.CreateFoodAsync(It.IsAny<IEnumerable<Food>>(), FoodWriteMode.Legacy, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Food> sent, FoodWriteMode _, CancellationToken _) =>
            {
                var batch = sent.ToList();
                created.AddRange(batch);
                return new BulkWrite<Food>(batch, 0);
            });

        await new FoodSocketCollection(foods.Object, Processing).AddAsync(
            JsonNode.Parse("""{"_id":"5f0c00000000000000000009","name":"Toast"}""")!.AsObject(), CancellationToken.None);

        created.Should().ContainSingle().Which.Id.Should().Be("5f0c00000000000000000009");
    }

    [Fact]
    public async Task An_activity_added_over_the_socket_is_a_live_write()
    {
        var activities = new Mock<IActivityService>();
        activities
            .Setup(a => a.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Activity> sent, WriteOrigin _, CancellationToken _) => new BulkWrite<Activity>(sent.ToList(), 0));

        var stored = await new ActivitySocketCollection(activities.Object, Mock.Of<IActivityDecomposer>()).AddAsync(
            JsonNode.Parse("""{"type":"exercise","mills":1780000000000}""")!.AsObject(), CancellationToken.None);

        stored.Should().ContainSingle();
        activities.Verify(
            a => a.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task An_entry_update_changes_only_the_fields_it_names()
    {
        Entry Stored() => new()
        {
            Id = "e1",
            Mills = 1780000000000,
            Type = "sgv",
            Sgv = 120,
            Mgdl = 120,
            Direction = "Flat",
            CreatedAtIsStored = true,
        };
        var stored = Stored();
        var before = Stored();
        var entries = new Mock<IEntryService>();
        Entry? saved = null;
        entries.Setup(e => e.GetEntryByIdAsync("e1", It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        entries
            .Setup(e => e.UpdateEntryAsync("e1", It.IsAny<Entry>(), It.IsAny<CancellationToken>()))
            .Callback((string _, Entry record, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Entry record, CancellationToken _) => record);
        var collection = new EntrySocketCollection(
            entries.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance));

        (await collection.ChangeAsync(
            "e1", JsonNode.Parse("""{"direction":"FortyFiveUp"}""")!.AsObject(), [], CancellationToken.None)).Should().BeTrue();

        saved.Should().BeEquivalentTo(before, options => options.Excluding(e => e.Direction).Excluding(e => e.DirectionEnum));
        saved!.Direction.Should().Be("FortyFiveUp");
    }

    [Fact]
    public async Task An_unset_of_an_entrys_type_leaves_it_the_type_a_new_entry_holds()
    {
        var stored = new Entry { Id = "e1", Mills = 1780000000000, Type = "mbg", Mgdl = 100 };
        var entries = new Mock<IEntryService>();
        Entry? saved = null;
        entries.Setup(e => e.GetEntryByIdAsync("e1", It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        entries
            .Setup(e => e.UpdateEntryAsync("e1", It.IsAny<Entry>(), It.IsAny<CancellationToken>()))
            .Callback((string _, Entry record, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Entry record, CancellationToken _) => record);
        var collection = new EntrySocketCollection(
            entries.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance));

        await collection.ChangeAsync("e1", new JsonObject(), ["type"], CancellationToken.None);

        saved!.Type.Should().Be(new Entry().Type);
    }

    [Theory]
    [InlineData("""{"type":5}""", "mbg")]
    [InlineData("""{"type":{"a":1}}""", "mbg")]
    [InlineData("""{"type":null}""", "sgv")]
    [InlineData("""{"type":"cal"}""", "cal")]
    public async Task A_set_of_an_entrys_type_keeps_the_stored_type_unless_it_is_a_string_or_null(string set, string type)
    {
        var (collection, saved) = StoredEntry(new Entry { Id = "e1", Mills = 1780000000000, Type = "mbg", Mgdl = 100 });

        (await collection.ChangeAsync("e1", JsonNode.Parse(set)!.AsObject(), [], CancellationToken.None)).Should().BeTrue();

        saved()!.Type.Should().Be(type);
    }

    [Theory]
    [InlineData("cal", """{"type":"mbg","mbg":120}""", null)]
    [InlineData("cal", """{"type":"mbg","isCalibration":true}""", true)]
    [InlineData("cal", """{"slope":900}""", true)]
    [InlineData("mbg", """{"type":"mbg","mbg":120}""", true)]
    public async Task A_cal_set_to_another_type_is_a_calibration_only_when_the_set_says_so(string storedType, string set, bool? expected)
    {
        var (collection, saved) = StoredEntry(new Entry { Id = "e1", Mills = 1780000000000, Type = storedType, IsCalibration = true });

        await collection.ChangeAsync("e1", JsonNode.Parse(set)!.AsObject(), [], CancellationToken.None);

        saved()!.IsCalibration.Should().Be(expected);
    }

    [Fact]
    public async Task An_unset_of_a_foods_unit_reads_as_a_food_without_one()
    {
        var stored = new Food { Id = "f1", Name = "Toast", Unit = "ml", Gi = 1 };
        var foods = new Mock<IFoodService>();
        Food? saved = null;
        foods.Setup(f => f.GetFoodByIdAsync("f1", It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        foods
            .Setup(f => f.UpdateFoodAsync("f1", It.IsAny<Food>(), FoodWriteMode.Legacy, It.IsAny<CancellationToken>()))
            .Callback((string _, Food record, FoodWriteMode _, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Food record, FoodWriteMode _, CancellationToken _) => record);

        await new FoodSocketCollection(foods.Object, Processing).ChangeAsync("f1", new JsonObject(), ["unit"], CancellationToken.None);

        saved!.Unit.Should().Be(new Food().Unit);
    }

    private static (EntrySocketCollection Collection, Func<Entry?> Saved) StoredEntry(Entry stored)
    {
        var entries = new Mock<IEntryService>();
        Entry? saved = null;
        entries.Setup(e => e.GetEntryByIdAsync(stored.Id!, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        entries
            .Setup(e => e.UpdateEntryAsync(stored.Id!, It.IsAny<Entry>(), It.IsAny<CancellationToken>()))
            .Callback((string _, Entry record, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Entry record, CancellationToken _) => record);
        return (
            new EntrySocketCollection(
                entries.Object,
                new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance)),
            () => saved);
    }

    [Fact]
    public async Task An_entry_update_sanitizes_the_text_it_names_and_leaves_the_rest()
    {
        var (collection, saved) = StoredEntry(new Entry { Id = "e1", Mills = 1780000000000, Type = "sgv", Sgv = 120, Mgdl = 120, Notes = "a & b" });

        await collection.ChangeAsync(
            "e1", JsonNode.Parse("""{"device":"<script>x</script>pump"}""")!.AsObject(), [], CancellationToken.None);

        (saved()!.Device, saved()!.Notes).Should().Be(("pump", "a & b"));
    }

    [Fact]
    public async Task An_entry_update_that_names_only_created_at_keeps_the_readings_time_and_offset()
    {
        var (collection, saved) = StoredEntry(new Entry { Id = "e1", Mills = 1780000000000, Type = "sgv", Sgv = 120, Mgdl = 120 });

        await collection.ChangeAsync(
            "e1", JsonNode.Parse("""{"created_at":"2026-12-03T14:00:00.000+10:00"}""")!.AsObject(), [], CancellationToken.None);

        (saved()!.Mills, saved()!.UtcOffset).Should().Be((1780000000000, 0));
    }

    [Fact]
    public async Task An_entry_update_that_names_the_date_and_other_fields_moves_the_reading()
    {
        var (collection, saved) = StoredEntry(new Entry { Id = "e1", Mills = 1780000000000, Type = "sgv", Sgv = 120, Mgdl = 120 });

        await collection.ChangeAsync(
            "e1", JsonNode.Parse("""{"direction":"Flat","date":1780003600000}""")!.AsObject(), [], CancellationToken.None);

        saved()!.Mills.Should().Be(1780003600000);
    }

    [Theory]
    [InlineData("""{"unit":""}""", "g", 1.0)]
    [InlineData("""{"gi":9}""", "ml", 2.0)]
    [InlineData("""{"name":"Rye"}""", "ml", 1.0)]
    public async Task A_food_update_applies_the_unit_and_glycemic_index_defaults_only_for_the_fields_it_names(
        string set, string unit, double gi)
    {
        var stored = new Food { Id = "f1", Name = "Toast", Unit = "ml", Gi = 1 };
        var foods = new Mock<IFoodService>();
        Food? saved = null;
        foods.Setup(f => f.GetFoodByIdAsync("f1", It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        foods
            .Setup(f => f.UpdateFoodAsync("f1", It.IsAny<Food>(), FoodWriteMode.Legacy, It.IsAny<CancellationToken>()))
            .Callback((string _, Food record, FoodWriteMode _, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Food record, FoodWriteMode _, CancellationToken _) => record);

        await new FoodSocketCollection(foods.Object, Processing).ChangeAsync(
            "f1", JsonNode.Parse(set)!.AsObject(), [], CancellationToken.None);

        (saved!.Unit, (double)saved.Gi).Should().Be((unit, gi));
    }

    [Fact]
    public async Task An_entry_update_that_names_the_date_moves_the_reading()
    {
        var stored = new Entry { Id = "e1", Mills = 1780000000000, Type = "sgv", Sgv = 120, Mgdl = 120 };
        var entries = new Mock<IEntryService>();
        Entry? saved = null;
        entries.Setup(e => e.GetEntryByIdAsync("e1", It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        entries
            .Setup(e => e.UpdateEntryAsync("e1", It.IsAny<Entry>(), It.IsAny<CancellationToken>()))
            .Callback((string _, Entry record, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Entry record, CancellationToken _) => record);
        var collection = new EntrySocketCollection(
            entries.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance));

        await collection.ChangeAsync(
            "e1", JsonNode.Parse("""{"date":1780003600000}""")!.AsObject(), [], CancellationToken.None);

        saved!.Mills.Should().Be(1780003600000);
    }

    [Fact]
    public async Task A_document_that_is_not_stored_is_not_found()
    {
        (await new FoodSocketCollection(Mock.Of<IFoodService>(), Processing).FindAsync("gone", CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task A_food_update_changes_only_the_fields_it_names_and_an_unset_removes_the_ones_it_names()
    {
        var stored = new Food { Id = "f1", Name = "Toast", Carbs = 15, Portion = 1, Unit = "g", Gi = 2, Category = "bread" };
        var foods = new Mock<IFoodService>();
        Food? saved = null;
        foods.Setup(f => f.GetFoodByIdAsync("f1", It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        foods
            .Setup(f => f.UpdateFoodAsync("f1", It.IsAny<Food>(), FoodWriteMode.Legacy, It.IsAny<CancellationToken>()))
            .Callback((string _, Food record, FoodWriteMode _, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Food record, FoodWriteMode _, CancellationToken _) => record);

        await new FoodSocketCollection(foods.Object, Processing).ChangeAsync(
            "f1", JsonNode.Parse("""{"name":"Rye"}""")!.AsObject(), ["category"], CancellationToken.None);

        saved!.Should().BeEquivalentTo(
            new Food { Id = "f1", Name = "Rye", Carbs = 15, Portion = 1, Unit = "g", Gi = 2, Category = new Food().Category });
    }

    [Fact]
    public async Task An_activity_id_that_names_nothing_finds_nothing()
    {
        var activities = new Mock<IActivityService>();
        activities
            .Setup(a => a.GetStoredActivitiesAsync("a", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        (await new ActivitySocketCollection(activities.Object, Mock.Of<IActivityDecomposer>())
            .FindAsync("a", CancellationToken.None)).Should().BeNull();
    }

    /// <summary>The scopes Nightscout's <c>api:*:create,update,delete</c> grants, which hold no heart rate, steps or sleep write.</summary>
    private static readonly IReadOnlySet<string> WritesEverything = Scope.Normalize(
    [
        Scope.GlucoseReadWrite, Scope.TreatmentsReadWrite, Scope.DevicesReadWrite, Scope.TherapyReadWrite,
        Scope.FoodReadWrite, Scope.AlertsReadWrite, Scope.SharingReadWrite,
    ]);

    private static readonly IReadOnlySet<string> HeartRateOnly = Scope.Normalize([Scope.HeartRateReadWrite]);

    private static async Task<(string Answer, Func<Activity?> Saved)> ActivityUpdate(
        LegacySocketEvent socketEvent, string data, IReadOnlySet<string> scopes, Activity stored,
        List<Activity>? judged = null)
    {
        var activities = new Mock<IActivityService>();
        activities
            .Setup(a => a.GetStoredActivitiesAsync("a", It.IsAny<CancellationToken>()))
            .ReturnsAsync([stored]);
        Activity? saved = null;
        activities
            .Setup(a => a.UpdateActivityAsync("a", It.IsAny<Activity>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback((string _, Activity record, WriteOrigin _, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Activity record, WriteOrigin _, CancellationToken _) => record);
        var decomposer = new Mock<IActivityDecomposer>();
        decomposer
            .Setup(d => d.RequiredWriteScope(It.IsAny<Activity>()))
            .Callback((Activity activity) => judged?.Add(activity))
            .Returns((Activity activity) => activity.Type == "heartrate" ? Scope.HeartRateReadWrite : Scope.TreatmentsReadWrite);
        var service = new LegacySocketWriteService(
            [new ActivitySocketCollection(activities.Object, decomposer.Object)],
            Processing, new FakeTimeProvider(), NullLogger<LegacySocketWriteService>.Instance);

        var answer = await service.HandleAsync(
            socketEvent,
            JsonDocument.Parse($$"""{"collection":"activity","_id":"a","data":{{data}}}""").RootElement,
            authorized: true,
            new LegacySocketPermissions(Read: true, Write: true, WriteTreatment: true) { WriteScopes = scopes },
            CancellationToken.None);
        return (answer.ToJsonString(), () => saved);
    }

    [Theory]
    [InlineData("""{"TYPE":"exercise","type":"heartrate"}""", "success", "heartrate")]
    [InlineData("""{"type":"heartrate","TYPE":"exercise"}""", "Not permitted", null)]
    public async Task A_dbUpdate_with_two_keys_for_one_field_is_judged_by_the_value_that_is_stored(
        string data, string result, string? type)
    {
        var (answer, saved) = await ActivityUpdate(
            LegacySocketEvent.DbUpdate, data, HeartRateOnly, new Activity { Id = "a", Type = "heartrate" });

        answer.Should().Be($$"""{"result":"{{result}}"}""");
        saved()?.Type.Should().Be(type);
    }

    [Fact]
    public async Task A_dbUpdateUnset_of_a_key_in_another_case_is_judged_by_the_record_it_leaves()
    {
        var (answer, saved) = await ActivityUpdate(
            LegacySocketEvent.DbUpdateUnset, """{"TYPE":1}""", HeartRateOnly, new Activity { Id = "a", Type = "heartrate" });

        answer.Should().Be("""{"result":"Not permitted"}""");
        saved().Should().BeNull();
    }

    private static Activity ExerciseWithBpm(int bpm) =>
        new() { Id = "a", Type = "exercise", AdditionalProperties = new() { ["bpm"] = bpm } };

    [Fact]
    public async Task A_dbUpdateUnset_of_an_extension_key_in_another_case_removes_nothing_and_is_judged_so()
    {
        var judged = new List<Activity>();
        var (answer, saved) = await ActivityUpdate(
            LegacySocketEvent.DbUpdateUnset, """{"BPM":1}""", WritesEverything, ExerciseWithBpm(60), judged);

        answer.Should().Be("""{"result":"success"}""");
        saved()!.AdditionalProperties.Should().ContainKey("bpm").And.HaveCount(1);
        judged[0].AdditionalProperties.Should().ContainKey("bpm").And.HaveCount(1);
    }

    [Fact]
    public async Task A_dbUpdate_of_an_extension_key_in_another_case_adds_a_field_and_is_judged_so()
    {
        var judged = new List<Activity>();
        var (answer, saved) = await ActivityUpdate(
            LegacySocketEvent.DbUpdate, """{"BPM":70}""", WritesEverything, ExerciseWithBpm(60), judged);

        answer.Should().Be("""{"result":"success"}""");
        saved()!.AdditionalProperties!.Keys.Should().BeEquivalentTo("bpm", "BPM");
        judged[0].AdditionalProperties!.Keys.Should().BeEquivalentTo(saved()!.AdditionalProperties!.Keys);
        JsonSerializer.Serialize(judged[0].AdditionalProperties!["bpm"]).Should().Be("60");
        JsonSerializer.Serialize(judged[0].AdditionalProperties!["BPM"]).Should().Be("70");
    }

    [Theory]
    [InlineData("additionalProperties")]
    [InlineData("AdditionalProperties")]
    public async Task A_dbUpdateUnset_of_the_extension_data_property_leaves_the_fields_stored_in_it(string name)
    {
        var (answer, saved) = await ActivityUpdate(
            LegacySocketEvent.DbUpdateUnset, $$"""{"{{name}}":1}""", WritesEverything,
            new Activity { Id = "a", Type = "exercise", AdditionalProperties = new() { ["bpm"] = 60 } });

        answer.Should().Be("""{"result":"success"}""");
        saved()!.AdditionalProperties.Should().ContainKey("bpm");
    }

    [Fact]
    public async Task A_dbUpdate_is_judged_and_written_on_one_read_of_the_activity()
    {
        var activities = new Mock<IActivityService>();
        activities
            .SetupSequence(a => a.GetStoredActivitiesAsync("a", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Activity { Id = "a", Type = "exercise" }])
            .ReturnsAsync([new Activity { Id = "a", Type = "heartrate" }]);
        Activity? saved = null;
        activities
            .Setup(a => a.UpdateActivityAsync("a", It.IsAny<Activity>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback((string _, Activity record, WriteOrigin _, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Activity record, WriteOrigin _, CancellationToken _) => record);
        var decomposer = new Mock<IActivityDecomposer>();
        decomposer
            .Setup(d => d.RequiredWriteScope(It.IsAny<Activity>()))
            .Returns((Activity activity) => activity.Type == "heartrate" ? Scope.HeartRateReadWrite : Scope.TreatmentsReadWrite);
        var service = new LegacySocketWriteService(
            [new ActivitySocketCollection(activities.Object, decomposer.Object)],
            Processing, new FakeTimeProvider(), NullLogger<LegacySocketWriteService>.Instance);

        var answer = await service.HandleAsync(
            LegacySocketEvent.DbUpdate,
            JsonDocument.Parse("""{"collection":"activity","_id":"a","data":{"notes":"walk"}}""").RootElement,
            authorized: true,
            new LegacySocketPermissions(Read: true, Write: true, WriteTreatment: true) { WriteScopes = WritesEverything },
            CancellationToken.None);

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        saved!.Type.Should().Be("exercise");
        activities.Verify(a => a.GetStoredActivitiesAsync("a", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_dbRemove_deletes_the_activity_as_a_live_write()
    {
        var activities = new Mock<IActivityService>();
        activities
            .Setup(a => a.GetStoredActivitiesAsync("a", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Activity { Id = "a", Type = "exercise" }]);
        activities
            .Setup(a => a.DeleteActivityAsync("a", WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var decomposer = new Mock<IActivityDecomposer>();
        decomposer
            .Setup(d => d.RequiredWriteScope(It.IsAny<Activity>()))
            .Returns(Scope.TreatmentsReadWrite);
        var service = new LegacySocketWriteService(
            [new ActivitySocketCollection(activities.Object, decomposer.Object)],
            Processing, new FakeTimeProvider(), NullLogger<LegacySocketWriteService>.Instance);

        var answer = await service.HandleAsync(
            LegacySocketEvent.DbRemove,
            JsonDocument.Parse("""{"collection":"activity","_id":"a"}""").RootElement,
            authorized: true,
            new LegacySocketPermissions(Read: true, Write: true, WriteTreatment: true) { WriteScopes = Scope.Normalize([Scope.FullAccess]) },
            CancellationToken.None);

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        activities.Verify(a => a.DeleteActivityAsync("a", WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_dbAdd_the_history_clamp_refuses_adds_nothing_and_the_rest_are_stored()
    {
        var activities = new Mock<IActivityService>();
        activities
            .Setup(a => a.GetStoredActivitiesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        activities
            .Setup(a => a.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Activity> sent, WriteOrigin _, CancellationToken _) =>
                sent.Single().Id == "hidden" ? throw new HistoryClampRefusalException() : new BulkWrite<Activity>(sent.ToList(), 0));
        var decomposer = new Mock<IActivityDecomposer>();
        decomposer.Setup(d => d.RequiredWriteScope(It.IsAny<Activity>())).Returns(Scope.TreatmentsReadWrite);
        var service = new LegacySocketWriteService(
            [new ActivitySocketCollection(activities.Object, decomposer.Object)],
            Processing, new FakeTimeProvider(), NullLogger<LegacySocketWriteService>.Instance);

        var answer = await service.HandleAsync(
            LegacySocketEvent.DbAdd,
            JsonDocument.Parse("""{"collection":"activity","data":[{"_id":"hidden","type":"exercise"},{"_id":"new","type":"exercise"}]}""").RootElement,
            authorized: true,
            new LegacySocketPermissions(Read: true, Write: true, WriteTreatment: true) { WriteScopes = Scope.Normalize([Scope.FullAccess]) },
            CancellationToken.None);

        answer.AsArray().Should().ContainSingle().Which!["_id"]!.GetValue<string>().Should().Be("new");
    }

    private static readonly Activity StoredHeartRate = new() { Id = "hr" };

    /// <summary>Routes the stored activity to heart rate and any other to a state span.</summary>
    private static ActivitySocketCollection Activities()
    {
        var activities = new Mock<IActivityService>();
        activities
            .Setup(a => a.GetStoredActivitiesAsync("hr", It.IsAny<CancellationToken>()))
            .ReturnsAsync([StoredHeartRate]);
        activities
            .Setup(a => a.GetStoredActivitiesAsync(It.Is<string>(id => id != "hr"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var decomposer = new Mock<IActivityDecomposer>();
        decomposer
            .Setup(d => d.RequiredWriteScope(It.IsAny<Activity>()))
            .Returns((Activity activity) => activity.Id == "hr" || activity.Type == "heartrate"
                ? Scope.HeartRateReadWrite
                : Scope.TreatmentsReadWrite);
        return new ActivitySocketCollection(activities.Object, decomposer.Object);
    }

    [Theory]
    [InlineData("heartrate", false)]
    [InlineData("exercise", true)]
    public void A_new_activity_needs_the_write_scope_of_the_storage_it_goes_to(string type, bool permitted)
    {
        Activities().Permits(JsonNode.Parse($$"""{"type":"{{type}}"}""")!.AsObject(), WritesEverything)
            .Should().Be(permitted);
    }

    [Fact]
    public async Task A_change_also_needs_the_write_scope_of_each_activity_its_id_names()
    {
        (await Activities().FindAsync("hr", CancellationToken.None))!
            .Permits(JsonNode.Parse("""{"type":"exercise"}""")!.AsObject(), WritesEverything)
            .Should().BeFalse();
    }

    [Fact]
    public async Task A_heart_rate_write_is_permitted_with_the_heart_rate_scope()
    {
        (await Activities().FindAsync("hr", CancellationToken.None))!
            .Permits(JsonNode.Parse("""{"type":"heartrate"}""")!.AsObject(), Scope.Normalize([Scope.HeartRateReadWrite]))
            .Should().BeTrue();
    }

    [Fact]
    public async Task An_activity_is_deleted_only_with_full_access_as_the_v1_DELETE_asks()
    {
        var found = (await Activities().FindAsync("hr", CancellationToken.None))!;

        (Activities().Permits(null, WritesEverything), found.Permits(null, WritesEverything)).Should().Be((false, false));
        (Activities().Permits(null, Scope.Normalize([Scope.FullAccess])), found.Permits(null, Scope.Normalize([Scope.FullAccess])))
            .Should().Be((true, true));
    }

    [Fact]
    public void Another_collection_checks_nothing_beyond_its_write_scope()
    {
        new FoodSocketCollection(Mock.Of<IFoodService>(), Processing).Permits(null, new HashSet<string>()).Should().BeTrue();
    }

    /// <summary>The id of an upload mostly names nothing, and a read by id then hashes every stored id.</summary>
    [Fact]
    public async Task A_dbAdd_of_an_entry_looks_its_id_up_as_the_id_of_an_upload()
    {
        const string id = "5e00000000000000000000a1";
        var entries = new Mock<IEntryService>();
        entries.Setup(e => e.GetUploadedEntryAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Entry { Id = id, Type = "sgv" });

        var added = await new EntrySocketCollection(entries.Object, Processing)
            .AddAsync(new JsonObject { ["_id"] = id, ["type"] = "sgv" }, CancellationToken.None);

        added.Should().BeEmpty();
        entries.Verify(e => e.GetEntryByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>An amount the food does not state is not in the document a change is merged into, and a removed one is not stated.</summary>
    [Fact]
    public async Task A_change_of_a_food_states_the_zeros_it_sets_and_none_it_removes()
    {
        var foods = new Mock<IFoodService>();
        Food? saved = null;
        foods.Setup(f => f.GetFoodByIdAsync("f1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Food { Id = "f1", Name = "Toast", Carbs = 15, Fat = 2 });
        foods
            .Setup(f => f.UpdateFoodAsync("f1", It.IsAny<Food>(), FoodWriteMode.Legacy, It.IsAny<CancellationToken>()))
            .Callback((string _, Food record, FoodWriteMode _, CancellationToken _) => saved = record)
            .ReturnsAsync((string _, Food record, FoodWriteMode _, CancellationToken _) => record);
        var collection = new FoodSocketCollection(foods.Object, Processing);

        var found = (await collection.FindAsync("f1", CancellationToken.None))!;
        found.Body.ContainsKey("protein").Should().BeFalse();
        await found.ChangeAsync(JsonNode.Parse("""{"energy":0}""")!.AsObject(), ["fat"], CancellationToken.None);

        Food.Amounts.Where(a => a.Get(saved!) is not null).Select(a => a.Name).Should().Equal("carbs", "energy");
        saved!.Fat.Should().Be(0);
    }
}
