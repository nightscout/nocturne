using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// A v3 profile or food uploaded without an identifier gets one that is a function of its collection and
/// <c>created_at</c> alone, so a repeat upload finds the stored document in any process; every other
/// document uploaded without one gets a fresh ObjectId.
/// </summary>
[Trait("Category", "Unit")]
public class V3UploadedIdentifierTests
{
    private const string CreatedAt = "2026-03-10T12:00:00.000Z";

    private readonly List<Profile> _profiles = [];
    private readonly List<Food> _foods = [];
    private readonly List<Settings> _settings = [];
    private readonly List<DeviceStatus> _deviceStatuses = [];

    private static string ExpectedId(string key)
    {
        var hex = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 12));
        return hex[..12] + "0" + hex[13..];
    }

    private static T WithContext<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private ProfileController ProfileController()
    {
        var writer = new Mock<IProfileWriteService>();
        writer
            .Setup(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Profile> p, CancellationToken _) =>
            {
                var list = p.ToList();
                _profiles.AddRange(list);
                return [.. list];
            });
        return WithContext(new ProfileController(
            Mock.Of<IProfileProjectionService>(),
            writer.Object,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<ProfileController>.Instance,
            Mock.Of<ICollectionLastModifiedReader>()));
    }

    private FoodController FoodController()
    {
        var foods = new Mock<IFoodService>();
        foods
            .Setup(f => f.CreateFoodAsync(It.IsAny<IEnumerable<Food>>(), It.IsAny<FoodWriteMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Food> f, FoodWriteMode _, CancellationToken _) =>
            {
                var list = f.ToList();
                _foods.AddRange(list);
                return new BulkWrite<Food>(list, 0);
            });
        return WithContext(new FoodController(
            Mock.Of<IFoodRepository>(),
            foods.Object,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<FoodController>.Instance));
    }

    private SettingsController SettingsController()
    {
        var settings = new Mock<ISettingsRepository>();
        settings
            .Setup(s => s.CreateSettingsAsync(It.IsAny<IEnumerable<Settings>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Settings> s, CancellationToken _) =>
            {
                var list = s.ToList();
                _settings.AddRange(list);
                return list;
            });
        return WithContext(new SettingsController(
            settings.Object,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<SettingsController>.Instance));
    }

    private DeviceStatusController DeviceStatusController()
    {
        var deviceStatuses = new Mock<IDeviceStatusService>();
        deviceStatuses
            .Setup(s => s.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<DeviceStatus> statuses, string? _, WriteOrigin _, CancellationToken _) =>
            {
                _deviceStatuses.AddRange(statuses);
                return new BulkWrite<DeviceStatus>(statuses, 0);
            });
        return WithContext(new DeviceStatusController(
            deviceStatuses.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            NullLogger<DeviceStatusController>.Instance));
    }

    private async Task<string?> PostedProfileId(string body)
    {
        _profiles.Clear();
        await ProfileController().CreateProfile(Json(body));
        return _profiles.Should().ContainSingle().Subject.Id;
    }

    private async Task<string?> PostedFoodId(string body)
    {
        _foods.Clear();
        await FoodController().CreateFood(Json(body));
        return _foods.Should().ContainSingle().Subject.Id;
    }

    [Fact]
    public async Task A_profile_without_an_identifier_gets_the_hash_of_its_collection_and_created_at()
    {
        var id = await PostedProfileId($$"""{"defaultProfile":"Default","created_at":"{{CreatedAt}}"}""");

        id.Should().Be(ExpectedId($"Profile:{CreatedAt}"));
        MongoObjectId.IsObjectId(id).Should().BeTrue();
    }

    [Fact]
    public async Task A_profile_posted_twice_gets_one_identifier_whatever_else_differs()
    {
        var first = await PostedProfileId($$"""{"defaultProfile":"Default","created_at":"{{CreatedAt}}"}""");
        var second = await PostedProfileId($$"""{"defaultProfile":"Other","units":"mmol","created_at":"{{CreatedAt}}"}""");

        second.Should().Be(first);
    }

    [Fact]
    public async Task Two_spellings_of_one_created_at_instant_give_one_profile_identifier()
    {
        var utc = await PostedProfileId("""{"defaultProfile":"Default","created_at":"2026-03-10T12:00:00.000Z"}""");
        var offset = await PostedProfileId("""{"defaultProfile":"Default","created_at":"2026-03-10T22:00:00+10:00"}""");

        offset.Should().Be(utc);
    }

    [Fact]
    public async Task A_profile_without_a_readable_created_at_gets_a_fresh_object_id_each_time()
    {
        var absent = await PostedProfileId("""{"defaultProfile":"Default"}""");
        var unreadable = await PostedProfileId("""{"defaultProfile":"Default","created_at":"not a date"}""");

        MongoObjectId.IsObjectId(absent).Should().BeTrue();
        MongoObjectId.IsObjectId(unreadable).Should().BeTrue();
        absent.Should().NotBe(unreadable);
    }

    [Fact]
    public async Task A_profile_keeps_the_identifier_it_was_posted_with()
    {
        var id = await PostedProfileId($$"""{"_id":"5f1d7a3b9c0e4a2b8d6c1e0f","created_at":"{{CreatedAt}}"}""");

        id.Should().Be("5f1d7a3b9c0e4a2b8d6c1e0f");
    }

    [Fact]
    public async Task A_food_without_an_identifier_gets_the_hash_of_its_collection_and_created_at()
    {
        var id = await PostedFoodId($$"""{"date":1773144000000,"name":"Apple","carbs":12,"created_at":"{{CreatedAt}}"}""");

        id.Should().Be(ExpectedId($"Food:{CreatedAt}"));
        MongoObjectId.IsObjectId(id).Should().BeTrue();
    }

    [Fact]
    public async Task A_food_posted_twice_gets_one_identifier_whatever_its_name()
    {
        var first = await PostedFoodId($$"""{"date":1773144000000,"name":"Apple","carbs":12,"created_at":"{{CreatedAt}}"}""");
        var second = await PostedFoodId($$"""{"date":1773144000000,"name":"Pear","carbs":9,"created_at":"{{CreatedAt}}"}""");

        second.Should().Be(first);
    }

    [Fact]
    public async Task Two_spellings_of_one_created_at_instant_give_one_food_identifier()
    {
        var utc = await PostedFoodId("""{"date":1773144000000,"name":"Apple","created_at":"2026-03-10T12:00:00.000Z"}""");
        var offset = await PostedFoodId("""{"date":1773144000000,"name":"Apple","created_at":"2026-03-10T22:00:00+10:00"}""");

        offset.Should().Be(utc);
    }

    [Fact]
    public async Task A_food_without_created_at_gets_a_fresh_object_id_each_time()
    {
        var first = await PostedFoodId("""{"date":1773144000000,"name":"Apple","carbs":12}""");
        var second = await PostedFoodId("""{"date":1773144000000,"name":"Apple","carbs":12}""");

        MongoObjectId.IsObjectId(first).Should().BeTrue();
        MongoObjectId.IsObjectId(second).Should().BeTrue();
        first.Should().NotBe(second);
    }

    [Fact]
    public async Task A_profile_and_a_food_with_one_created_at_get_different_identifiers()
    {
        var profile = await PostedProfileId($$"""{"defaultProfile":"Default","created_at":"{{CreatedAt}}"}""");
        var food = await PostedFoodId($$"""{"date":1773144000000,"name":"Apple","created_at":"{{CreatedAt}}"}""");

        food.Should().NotBe(profile);
    }

    [Fact]
    public async Task A_hashed_identifier_is_never_read_as_a_rows_own_id()
    {
        for (var second = 0; second < 60; second++)
        {
            var at = $"2026-03-10T12:00:{second:00}.000Z";
            var id = await PostedProfileId($$"""{"defaultProfile":"Default","created_at":"{{at}}"}""");

            MongoObjectId.IsGuidPrefixShaped(id).Should().BeFalse();
            MongoObjectId.TryGetOwnIdRange(id, out _, out _).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Settings_without_an_identifier_get_a_fresh_object_id_each_time()
    {
        await SettingsController().CreateSettings(Json("""{"key":"aaps"}"""));
        await SettingsController().CreateSettings(Json("""{"key":"aaps"}"""));

        _settings.Should().HaveCount(2);
        _settings.Should().OnlyContain(s => MongoObjectId.IsObjectId(s.Id));
        _settings[0].Id.Should().NotBe(_settings[1].Id);
    }

    [Fact]
    public async Task A_device_status_without_an_identifier_gets_a_fresh_object_id_each_time()
    {
        const string body = """{"device":"openaps://phone","app":"AAPS","mills":1727654400000}""";

        await DeviceStatusController().CreateDeviceStatus(Json(body));
        await DeviceStatusController().CreateDeviceStatus(Json(body));

        _deviceStatuses.Should().HaveCount(2);
        _deviceStatuses.Should().OnlyContain(d => MongoObjectId.IsObjectId(d.Id));
        _deviceStatuses[0].Id.Should().NotBe(_deviceStatuses[1].Id);
    }

    [Fact]
    public async Task Entries_without_an_identifier_get_a_fresh_object_id_and_keep_a_posted_one()
    {
        var created = new List<Entry>();
        var entries = new Mock<IEntryService>();
        entries
            .Setup(e => e.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Entry> e, WriteOrigin _, CancellationToken _) =>
            {
                var list = e.ToList();
                created.AddRange(list);
                return new BulkWrite<Entry>(list, 0);
            });
        var controller = WithContext(new EntriesController(
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            entries.Object,
            NullLogger<EntriesController>.Instance));

        await controller.CreateEntries(
        [
            new Entry { Type = "sgv", Mgdl = 100, Mills = 1727654400000 },
            new Entry { Type = "sgv", Mgdl = 100, Mills = 1727654400000 },
            new Entry { Id = "5f1d7a3b9c0e4a2b8d6c1e0f", Type = "sgv", Mgdl = 100, Mills = 1727654700000 },
        ]);

        created.Should().HaveCount(3);
        MongoObjectId.IsObjectId(created[0].Id).Should().BeTrue();
        MongoObjectId.IsObjectId(created[1].Id).Should().BeTrue();
        created[0].Id.Should().NotBe(created[1].Id);
        created[2].Id.Should().Be("5f1d7a3b9c0e4a2b8d6c1e0f");
    }
}
