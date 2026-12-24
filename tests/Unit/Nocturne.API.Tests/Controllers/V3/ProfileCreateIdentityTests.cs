using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// The id a v3 profile posted without one is stored under, which is what the profile store
/// deduplicates on (#5879).
/// </summary>
[Trait("Category", "Unit")]
public class ProfileCreateIdentityTests
{
    private const string Body = """{"defaultProfile":"Default","created_at":"2024-09-30T00:00:00.000Z","store":{}}""";

    [Fact]
    public async Task The_same_profile_gets_the_same_identifier_from_any_controller()
    {
        var first = await StoredIdAsync(Body);
        var second = await StoredIdAsync(Body);

        first.Should().Be(second);
        first.Should().Be("4e5545687fbc07bf1f29620d", "the id may not depend on the process that made it");
    }

    [Fact]
    public async Task The_same_moment_written_another_way_gets_the_same_identifier()
    {
        var offset = await StoredIdAsync("""{"defaultProfile":"Default","created_at":"2024-09-30T10:00:00+10:00","store":{}}""");

        offset.Should().Be(await StoredIdAsync(Body));
    }

    [Fact]
    public async Task A_profile_without_created_at_is_identified_by_its_date()
    {
        var dated = await StoredIdAsync("""{"defaultProfile":"Default","date":1727654400000,"store":{}}""");

        dated.Should().Be(await StoredIdAsync(Body));
    }

    [Theory]
    [InlineData("""{"defaultProfile":"Default","created_at":"2024-09-30T00:00:01.000Z","store":{}}""")]
    [InlineData("""{"defaultProfile":"Default","date":1727654401000,"store":{}}""")]
    [InlineData("""{"defaultProfile":"Night","created_at":"2024-09-30T00:00:00.000Z","store":{}}""")]
    public async Task Another_created_at_or_default_profile_gets_another_identifier(string body)
    {
        var id = await StoredIdAsync(body);

        MongoObjectId.IsObjectId(id).Should().BeTrue();
        id.Should().NotBe(await StoredIdAsync(Body));
    }

    [Theory]
    [InlineData("""{"defaultProfile":"Default","store":{}}""")]
    [InlineData("""{"defaultProfile":"Default","date":0,"store":{}}""")]
    [InlineData("""{"defaultProfile":"Default","date":9223372036854775807,"store":{}}""")]
    public async Task A_profile_naming_no_moment_gets_a_fresh_identifier_each_time(string body)
    {
        var first = await StoredIdAsync(body);
        var second = await StoredIdAsync(body);

        MongoObjectId.IsObjectId(first).Should().BeTrue();
        MongoObjectId.IsObjectId(second).Should().BeTrue();
        first.Should().NotBe(second);
    }

    [Fact]
    public async Task A_profile_keeps_its_uploaded_identifier()
    {
        var id = await StoredIdAsync(
            """{"_id":"5f1a2b3c4d5e6f7a8b9c0d1e","defaultProfile":"Default","created_at":"2024-09-30T00:00:00.000Z","store":{}}""");

        id.Should().Be("5f1a2b3c4d5e6f7a8b9c0d1e");
    }

    [Fact]
    public async Task The_same_food_gets_the_same_identifier_and_another_name_or_date_its_own()
    {
        var written = new List<Food>();
        var repository = new Mock<IFoodRepository>();
        repository
            .Setup(r => r.CreateFoodAsync(It.IsAny<IEnumerable<Food>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Food> foods, WriteOrigin _, CancellationToken _) =>
            {
                var list = foods.ToList();
                written.AddRange(list);
                return list;
            });
        var controller = new FoodController(
            repository.Object,
            FoodServices.Over(repository.Object),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<FoodController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        await controller.CreateFood(Json("""{"name":"Apple","carbs":12,"date":1727654400000}"""));
        await controller.CreateFood(Json("""{"name":"Apple","carbs":14,"date":1727654400000}"""));
        await controller.CreateFood(Json("""{"name":"Pear","carbs":12,"date":1727654400000}"""));
        await controller.CreateFood(Json("""{"name":"Apple","carbs":12,"date":1727654401000}"""));

        written.Should().HaveCount(4).And.OnlyContain(f => MongoObjectId.IsObjectId(f.Id));
        written[1].Id.Should().Be(written[0].Id);
        written.Select(f => f.Id).Distinct().Should().HaveCount(3);
    }

    private static async Task<string?> StoredIdAsync(string body)
    {
        var written = new List<Profile>();
        var writer = new Mock<IProfileWriteService>();
        writer
            .Setup(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Profile> profiles, CancellationToken _) =>
            {
                var list = profiles.ToList();
                written.AddRange(list);
                return [.. list];
            });
        var controller = new ProfileController(
            ProfileProjectionDoubles.Empty(),
            writer.Object,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<ProfileController>.Instance,
            Mock.Of<ICollectionLastModifiedReader>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        await controller.CreateProfile(Json(body));

        return written.Should().ContainSingle().Subject.Id;
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
