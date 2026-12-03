using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;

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
        { new ActivitySocketCollection(Mock.Of<IActivityService>()), "activity" },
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
    public async Task An_activity_id_that_names_nothing_finds_nothing()
    {
        var activities = new Mock<IActivityService>();
        activities
            .Setup(a => a.GetStoredActivitiesAsync("a", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        (await new ActivitySocketCollection(activities.Object).FindAsync("a", CancellationToken.None)).Should().BeNull();
    }
}
