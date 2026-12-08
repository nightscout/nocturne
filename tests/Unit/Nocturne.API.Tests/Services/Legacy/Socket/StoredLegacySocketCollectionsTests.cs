using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Health;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

/// <summary>The collections upstream's socket writes with no dedup of their own.</summary>
[Trait("Category", "Unit")]
public class StoredLegacySocketCollectionsTests
{
    public static TheoryData<ILegacySocketCollection, string> Collections() => new()
    {
        {
            new EntrySocketCollection(
                Mock.Of<IEntryService>(),
                new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance)),
            "entries"
        },
        { new FoodSocketCollection(Mock.Of<IFoodService>()), "food" },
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

        await new FoodSocketCollection(foods.Object).AddAsync(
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

        await new FoodSocketCollection(foods.Object).AddAsync(
            JsonNode.Parse("""{"_id":"5f0c00000000000000000009","name":"Toast"}""")!.AsObject(), CancellationToken.None);

        created.Should().ContainSingle().Which.Id.Should().Be("5f0c00000000000000000009");
    }

    [Fact]
    public async Task An_activity_added_over_the_socket_is_a_live_write()
    {
        var activities = new Mock<IActivityService>();
        activities
            .Setup(a => a.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Activity> sent, WriteOrigin _, CancellationToken _) => sent.ToList());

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
            UtcOffset = 0,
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

        saved.Should().BeEquivalentTo(before, options => options.Excluding(e => e.Direction).Excluding(e => e.DirectionEnum).Excluding(e => e.CreatedAt));
        saved!.Direction.Should().Be("FortyFiveUp");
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
    public async Task An_update_of_a_document_that_is_no_longer_stored_has_nothing_to_change()
    {
        var foods = new Mock<IFoodService>();

        (await new FoodSocketCollection(foods.Object).ChangeAsync(
            "gone", JsonNode.Parse("""{"name":"Rye"}""")!.AsObject(), [], CancellationToken.None)).Should().BeTrue();

        foods.Verify(
            f => f.UpdateFoodAsync(It.IsAny<string>(), It.IsAny<Food>(), It.IsAny<FoodWriteMode>(), It.IsAny<CancellationToken>()),
            Times.Never);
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

        await new FoodSocketCollection(foods.Object).ChangeAsync(
            "f1", JsonNode.Parse("""{"name":"Rye"}""")!.AsObject(), ["category"], CancellationToken.None);

        saved!.Should().BeEquivalentTo(
            new Food { Id = "f1", Name = "Rye", Carbs = 15, Portion = 1, Unit = "g", Gi = 2, Category = null });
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
    public async Task A_new_activity_needs_the_write_scope_of_the_storage_it_goes_to(string type, bool permitted)
    {
        (await Activities().PermitsAsync(
                null, JsonNode.Parse($$"""{"type":"{{type}}"}""")!.AsObject(), WritesEverything, CancellationToken.None))
            .Should().Be(permitted);
    }

    [Theory]
    [InlineData("hr", false)]
    [InlineData("other", true)]
    public async Task A_change_also_needs_the_write_scope_of_each_activity_its_id_names(string id, bool permitted)
    {
        (await Activities().PermitsAsync(
                id, JsonNode.Parse("""{"type":"exercise"}""")!.AsObject(), WritesEverything, CancellationToken.None))
            .Should().Be(permitted);
    }

    [Fact]
    public async Task A_heart_rate_write_is_permitted_with_the_heart_rate_scope()
    {
        (await Activities().PermitsAsync(
                "hr", JsonNode.Parse("""{"type":"heartrate"}""")!.AsObject(),
                Scope.Normalize([Scope.HeartRateReadWrite]), CancellationToken.None))
            .Should().BeTrue();
    }

    [Fact]
    public async Task An_activity_is_deleted_only_with_full_access_as_the_v1_DELETE_asks()
    {
        (await Activities().PermitsAsync("other", null, WritesEverything, CancellationToken.None)).Should().BeFalse();
        (await Activities().PermitsAsync("other", null, Scope.Normalize([Scope.FullAccess]), CancellationToken.None))
            .Should().BeTrue();
    }

    [Fact]
    public async Task Another_collection_checks_nothing_beyond_its_write_scope()
    {
        (await new FoodSocketCollection(Mock.Of<IFoodService>())
                .PermitsAsync("a", null, new HashSet<string>(), CancellationToken.None))
            .Should().BeTrue();
    }
}
