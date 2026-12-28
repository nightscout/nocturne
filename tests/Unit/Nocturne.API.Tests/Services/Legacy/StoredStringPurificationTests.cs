using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.API.Tests.Controllers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.DeviceStatuses;
using Nocturne.API.Tests.Services.Legacy.Socket;
using Nocturne.API.Tests.Services.Profiles;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;
using V1 = Nocturne.API.Controllers.V1;
using V3 = Nocturne.API.Controllers.V3;

namespace Nocturne.API.Tests.Services.Legacy;

/// <summary>
/// Every string of an entry, treatment, device status, profile and food a v1 or v3 write stores is
/// purified as Nightscout 15.0.9's <c>purifyObject</c> purifies it.
/// </summary>
[Trait("Category", "Unit")]
public class StoredStringPurificationTests(ITestOutputHelper output)
{
    private const string Script = "<script>alert(1)</script>x";

    private static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    [Theory]
    [InlineData("BG < 70 & falling")]
    [InlineData("Tom & Jerry")]
    [InlineData("<3")]
    [InlineData("plain text")]
    [InlineData("507f1f77bcf86cd799439011")]
    [InlineData("https://example.com/a?b=1&c=2")]
    [InlineData("Meal Bolus")]
    [InlineData("2026-12-13T01:02:03.000Z")]
    [InlineData("Tom & Jerry <b>x</b>")]
    public void Text_with_no_markup_to_remove_is_kept_as_sent(string text) =>
        Processing.SanitizeHtml(text).Should().Be(text);

    [Theory]
    [InlineData(Script, "x")]
    [InlineData("<b>bold</b>", "<b>bold</b>")]
    [InlineData("a<script>alert(1)</script>", "a")]
    public void Markup_is_sanitized_by_the_allow_list(string text, string expected) =>
        Processing.SanitizeHtml(text).Should().Be(expected);

    [Fact]
    public void An_entry_stores_every_string_sanitized_the_way_a_treatment_does()
    {
        var entry = Processing.ProcessEntry(new Entry { Type = "sgv", Device = "xDrip", Notes = Script, Direction = Script });
        var treatment = Processing.ProcessTreatment(new Treatment { EventType = "Note", Notes = Script, PumpType = Script });

        entry.Notes.Should().Be(treatment.Notes).And.Be("x");
        entry.Direction.Should().Be("x");
        treatment.PumpType.Should().Be("x");
        entry.Type.Should().Be("sgv");
        entry.Device.Should().Be("xDrip");
    }

    [Fact]
    public void An_entry_keeps_the_strings_it_holds_in_nested_objects_sanitized()
    {
        var entry = new Entry { Type = "sgv", Meta = new() { ["note"] = Script, ["count"] = 3, ["nested"] = new Dictionary<string, object> { ["deep"] = Script } } };

        Processing.PurifyDocument(entry);

        entry.Meta!["note"].Should().Be("x");
        entry.Meta["count"].Should().Be(3);
        ((Dictionary<string, object>)entry.Meta["nested"])["deep"].Should().Be("x");
    }

    [Fact]
    public void A_treatment_sanitizes_strings_no_attribute_marks_and_its_uploaded_extras()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>(
            """{"eventType":"Note","pumpType":"@S@","bolusCalculatorResult":"@S@","uuid":"<b>u1</b>x","NSCLIENT_ID":"@S@","extra":{"inner":["@S@"]}}""".Replace("@S@", Script))!;

        Processing.ProcessTreatment(treatment);

        treatment.PumpType.Should().Be("x");
        treatment.BolusCalculatorResult.Should().Be("x");
        treatment.AdditionalProperties!["NSCLIENT_ID"].ToString().Should().Be("x");
        treatment.AdditionalProperties["uuid"].ToString().Should().Be("<b>u1</b>x");
        ((JsonElement)treatment.AdditionalProperties["extra"]).GetRawText().Should().Be("""{"inner":["x"]}""");
    }

    [Fact]
    public void A_device_status_sanitizes_its_nested_objects_and_extension_data()
    {
        var status = JsonSerializer.Deserialize<DeviceStatus>(
            """{"device":"@S@","pump":{"manufacturer":"@S@","model":"Model & Co"},"openaps":{"version":"@S@"},"configuration":{"name":"@S@","n":4}}""".Replace("@S@", Script))!;

        Processing.PurifyDocument(status);

        status.Device.Should().Be("x");
        status.Pump!.Manufacturer.Should().Be("x");
        status.Pump.Model.Should().Be("Model & Co");
        status.OpenAps!.Version.Should().Be("x");
        status.ExtensionData!["configuration"].GetRawText().Should().Be("""{"name":"x","n":4}""");
    }

    [Fact]
    public void A_profile_sanitizes_its_store_and_leaves_numbers_and_times_alone()
    {
        var profile = new Profile
        {
            EnteredBy = Script,
            DefaultProfile = "Default & Co",
            Units = "mg/dL",
            Store = new()
            {
                ["Default"] = new ProfileData { Timezone = Script, Units = "mg/dL", Dia = 5, Basal = [new TimeValue { Time = "00:00", Value = 0.8 }] },
            },
        };

        Processing.PurifyDocument(profile);

        profile.EnteredBy.Should().Be("x");
        profile.Store["Default"].Timezone.Should().Be("x");
        profile.DefaultProfile.Should().Be("Default & Co");
        profile.Units.Should().Be("mg/dL");
        profile.Store["Default"].Dia.Should().Be(5);
        profile.Store["Default"].Basal.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Time = "00:00", Value = 0.8 });
    }

    [Fact]
    public void A_named_change_sanitizes_only_the_members_it_names()
    {
        var entry = new Entry { Type = "sgv", Notes = Script, Direction = Script, Meta = new() { ["a"] = Script } };

        Processing.SanitizeNamed(entry, ["notes", "meta"]);

        entry.Notes.Should().Be("x");
        entry.Meta!["a"].Should().Be("x");
        entry.Direction.Should().Be(Script);
    }

    [Fact]
    public void A_walk_of_ten_thousand_entries_costs_little_more_than_their_timestamps()
    {
        var entries = Enumerable.Range(0, 10_000)
            .Select(i => new Entry { Type = "sgv", Device = "xDrip-DexcomG6", Sgv = 100 + i % 50, Mills = 1_700_000_000_000 + i * 300_000L, Notes = "BG < 70 & falling", Direction = "Flat" })
            .ToList();
        Processing.ProcessEntry(new Entry { Type = "sgv", Mills = 1_700_000_000_000 });

        var timestamps = Stopwatch.StartNew();
        foreach (var entry in entries)
            Processing.ProcessTimestamp(entry);
        timestamps.Stop();

        var walk = Stopwatch.StartNew();
        foreach (var entry in entries)
            Processing.ProcessEntry(entry);
        walk.Stop();

        output.WriteLine($"10,000 entries: timestamps only {timestamps.ElapsedMilliseconds} ms, ProcessEntry {walk.ElapsedMilliseconds} ms");
        walk.ElapsedMilliseconds.Should().BeLessThan(2_000);
        entries.Should().OnlyContain(entry => entry.Notes == "BG < 70 & falling");
    }

    [Fact]
    public async Task A_v1_device_status_create_stores_every_string_sanitized()
    {
        var (service, created) = DeviceStatusStoragePurificationTests.Real();
        var controller = new V1.DeviceStatusController(service, Processing, TimeProvider.System, NullLogger<V1.DeviceStatusController>.Instance);

        await WithContext(controller).CreateDeviceStatus(Json("""{"device":"loop://phone","pump":{"manufacturer":"@S@"},"uploader":{"name":"@S@"}}""".Replace("@S@", Script)));

        var stored = created.Should().ContainSingle().Subject;
        stored.Device.Should().Be("loop://phone");
        stored.Pump!.Manufacturer.Should().Be("x");
        stored.Uploader!.Name.Should().Be("x");
    }

    [Fact]
    public async Task A_v3_device_status_create_stores_every_string_sanitized()
    {
        var (service, created) = DeviceStatusStoragePurificationTests.Real();
        var controller = new V3.DeviceStatusController(service, Processing, NullLogger<V3.DeviceStatusController>.Instance);

        await WithContext(controller).CreateDeviceStatus(Json("""{"device":"openaps://phone","app":"AAPS","openaps":{"version":"@S@"}}""".Replace("@S@", Script)));

        var stored = created.Should().ContainSingle().Subject;
        stored.Device.Should().Be("openaps://phone");
        stored.OpenAps!.Version.Should().Be("x");
    }

    [Fact]
    public async Task A_v3_device_status_create_whose_device_is_only_markup_is_a_bad_request()
    {
        var created = new List<DeviceStatus>();
        var controller = new V3.DeviceStatusController(DeviceStatuses(created), Processing, NullLogger<V3.DeviceStatusController>.Instance);

        var result = await WithContext(controller).CreateDeviceStatus(Json("""{"device":"@S@","app":"AAPS"}""".Replace("@S@", "<script>alert(1)</script>")));

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        created.Should().BeEmpty();
    }

    [Fact]
    public async Task A_v3_device_status_replace_stores_every_string_sanitized()
    {
        var replaced = new List<DeviceStatus>();
        var service = new Mock<IDeviceStatusService>();
        service
            .Setup(s => s.ReplaceDeviceStatusAsync(It.IsAny<string>(), It.IsAny<DeviceStatus>(), It.IsAny<CancellationToken>()))
            .Callback<string, DeviceStatus, CancellationToken>((_, status, _) => replaced.Add(status))
            .ReturnsAsync((string _, DeviceStatus status, CancellationToken _) => status);
        var controller = new V3.DeviceStatusController(service.Object, Processing, NullLogger<V3.DeviceStatusController>.Instance);

        await WithContext(controller).UpdateDeviceStatus("5f0000000000000000000001", Json("""{"device":"openaps://phone","app":"AAPS","pump":{"model":"@S@"}}""".Replace("@S@", Script)));

        replaced.Should().ContainSingle().Which.Pump!.Model.Should().Be("x");
    }

    [Fact]
    public async Task A_v1_profile_create_with_a_markup_only_created_at_stamps_the_arrival_time()
    {
        var (writer, created) = ProfileStoragePurificationTests.Real();
        var controller = new V1.ProfileController(
            Mock.Of<IProfileProjectionService>(), writer, Processing, NullLogger<V1.ProfileController>.Instance,
            Mock.Of<ICollectionLastModifiedReader>(), TimeProvider.System);

        await WithContext(controller).CreateProfiles(Json("""{"defaultProfile":"Default","created_at":"<script>x</script>","store":{"Default":{"timezone":"UTC","dia":5}}}"""));

        created.Should().ContainSingle().Which.CreatedAt.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_v3_profile_create_generates_its_identifier_from_the_purified_default_profile_and_created_at()
    {
        string?[] ids = new string?[2];
        for (var i = 0; i < 2; i++)
        {
            var (writer, created) = ProfileStoragePurificationTests.Real();
            var controller = new V3.ProfileController(
                ProfileProjectionDoubles.Empty(), writer, Processing,
                NullLogger<V3.ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>());
            var name = i == 0 ? "Default" : "<script>x</script>Default";
            var at = i == 0 ? "2026-12-13T00:00:00.000Z" : "<script>x</script>2026-12-13T00:00:00.000Z";

            await WithContext(controller).CreateProfile(Json("""{"defaultProfile":"@N@","created_at":"@A@","store":{"Default":{"timezone":"UTC","dia":5}}}""".Replace("@N@", name).Replace("@A@", at)));

            ids[i] = created.Should().ContainSingle().Subject.Id;
        }

        ids[0].Should().NotBeNullOrEmpty();
        ids[1].Should().Be(ids[0]);
    }

    [Fact]
    public async Task A_v3_profile_create_whose_created_at_holds_markup_looks_up_the_document_its_clean_spelling_derives()
    {
        const string Body = """{"defaultProfile":"Default","created_at":"@A@","store":{"Default":{"timezone":"UTC","dia":5}}}""";
        var (clean, created) = ProfileStoragePurificationTests.Real();
        await WithContext(new V3.ProfileController(
                ProfileProjectionDoubles.Empty(), clean, Processing,
                NullLogger<V3.ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>()))
            .CreateProfile(Json(Body.Replace("@A@", "2026-12-13T00:00:00.000Z")));
        var id = created.Should().ContainSingle().Subject.Id!;
        var projection = new Mock<IProfileProjectionService>();
        projection
            .Setup(p => p.GetProfileByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Profile { Id = id, CreatedAt = "2026-12-13T00:00:00.000Z", DefaultProfile = "Default" });
        var writer = new Mock<IProfileWriteService>();
        writer
            .Setup(w => w.UpdateProfileAsync(id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Profile profile, CancellationToken _) => new ProfileUpdate(profile, null));
        var controller = new V3.ProfileController(
            projection.Object, writer.Object, Processing,
            NullLogger<V3.ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>());

        var result = await WithContext(controller).CreateProfile(Json(Body.Replace("@A@", "<script>x</script>2026-12-13T00:00:00.000Z")));

        result.Should().BeOfType<OkObjectResult>();
        writer.Verify(w => w.UpdateProfileAsync(id, It.IsAny<Profile>(), It.IsAny<CancellationToken>()), Times.Once);
        writer.Verify(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_v3_profile_create_with_a_markup_only_id_is_given_a_generated_identifier()
    {
        var (writer, created) = ProfileStoragePurificationTests.Real();
        var controller = new V3.ProfileController(
            ProfileProjectionDoubles.Empty(), writer, Processing,
            NullLogger<V3.ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>());

        await WithContext(controller).CreateProfile(Json("""{"_id":"<script>x</script>","defaultProfile":"Default","created_at":"2026-12-13T00:00:00.000Z","store":{"Default":{"timezone":"UTC","dia":5}}}"""));

        MongoObjectId.IsObjectId(created.Should().ContainSingle().Subject.Id).Should().BeTrue();
    }

    [Fact]
    public async Task A_v1_profile_create_stores_every_string_sanitized()
    {
        var (writer, created) = ProfileStoragePurificationTests.Real();
        var controller = new V1.ProfileController(
            Mock.Of<IProfileProjectionService>(), writer, Processing, NullLogger<V1.ProfileController>.Instance,
            Mock.Of<ICollectionLastModifiedReader>(), TimeProvider.System);

        await WithContext(controller).CreateProfiles(Json("""{"defaultProfile":"Default","startDate":"2026-12-13T00:00:00.000Z","enteredBy":"@S@","store":{"Default":{"timezone":"@S@","dia":5}}}""".Replace("@S@", Script)));

        var stored = created.Should().ContainSingle().Subject;
        stored.EnteredBy.Should().Be("x");
        stored.Store["Default"].Timezone.Should().Be("x");
        stored.StartDate.Should().Be("2026-12-13T00:00:00.000Z");
    }

    [Fact]
    public async Task A_v3_profile_create_stores_every_string_sanitized()
    {
        var (writer, created) = ProfileStoragePurificationTests.Real();
        var controller = new V3.ProfileController(
            ProfileProjectionDoubles.Empty(), writer, Processing,
            NullLogger<V3.ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>());

        await WithContext(controller).CreateProfile(Json("""{"defaultProfile":"Default","startDate":"2026-12-13T00:00:00.000Z","enteredBy":"@S@","store":{"Default":{"timezone":"@S@","dia":5}}}""".Replace("@S@", Script)));

        var stored = created.Should().ContainSingle().Subject;
        stored.EnteredBy.Should().Be("x");
        stored.Store["Default"].Timezone.Should().Be("x");
    }

    [Fact]
    public async Task A_legacy_food_write_sanitizes_every_string_and_a_plain_name_is_kept()
    {
        var created = new List<Food>();
        var repository = new Mock<IFoodRepository>();
        repository
            .Setup(r => r.CreateFoodAsync(It.IsAny<IEnumerable<Food>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Food>, WriteOrigin, CancellationToken>((foods, _, _) => created.AddRange(foods))
            .ReturnsAsync((IEnumerable<Food> foods, WriteOrigin _, CancellationToken _) => foods);
        var service = FoodServices.Over(repository.Object);

        await service.CreateFoodAsync(
            [
                new Food { Name = Script, Category = "Fruit & Veg", Foods = [new QuickPickFood { Name = Script }] },
                new Food { Name = "Mac & Cheese", Category = "Dinner" },
            ],
            FoodWriteMode.Legacy);

        created[0].Name.Should().Be("x");
        created[0].Category.Should().Be("Fruit & Veg");
        created[0].Foods![0].Name.Should().Be("x");
        created[1].Name.Should().Be("Mac & Cheese");
    }

    [Fact]
    public async Task A_native_food_write_sanitizes_the_same_way_and_still_trims()
    {
        var created = new List<Food>();
        var repository = new Mock<IFoodRepository>();
        repository
            .Setup(r => r.CreateFoodAsync(It.IsAny<IEnumerable<Food>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Food>, WriteOrigin, CancellationToken>((foods, _, _) => created.AddRange(foods))
            .ReturnsAsync((IEnumerable<Food> foods, WriteOrigin _, CancellationToken _) => foods);

        await FoodServices.Over(repository.Object).CreateNativeFoodAsync(new Food { Name = "  <b>Apple</b> & pear  ", Category = Script });

        created.Should().ContainSingle().Which.Name.Should().Be("<b>Apple</b> & pear");
        created[0].Category.Should().Be("x");
    }

    [Fact]
    public async Task A_socket_device_status_and_profile_write_sanitizes_every_string()
    {
        var statuses = new List<DeviceStatus>();
        var statusCollection = new DeviceStatusSocketCollection(DeviceStatuses(statuses), Processing);
        var profiles = new List<Profile>();
        var profileCollection = new ProfileSocketCollection(Mock.Of<IProfileProjectionService>(), ProfileWriter(profiles), Processing, TimeProvider.System);

        await statusCollection.AddAsync(JsonNode.Parse("""{"device":"loop://x","pump":{"model":"@S@"}}""".Replace("@S@", Script))!.AsObject(), CancellationToken.None);
        await profileCollection.AddAsync(JsonNode.Parse("""{"defaultProfile":"Default","store":{"Default":{"timezone":"@S@"}}}""".Replace("@S@", Script))!.AsObject(), CancellationToken.None);

        statuses.Should().ContainSingle().Which.Pump!.Model.Should().Be("x");
        profiles.Should().ContainSingle().Which.Store["Default"].Timezone.Should().Be("x");
    }

    [Fact]
    public async Task A_v1_profile_replace_stores_every_string_sanitized()
    {
        var saved = new List<Profile>();
        var writer = new Mock<IProfileWriteService>();
        writer
            .Setup(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .Callback<string, Profile, CancellationToken>((_, profile, _) => saved.Add(profile))
            .ReturnsAsync((string _, Profile profile, CancellationToken _) => new ProfileUpdate(profile, null));
        var controller = new V1.ProfileController(
            Mock.Of<IProfileProjectionService>(), writer.Object, Processing, NullLogger<V1.ProfileController>.Instance,
            Mock.Of<ICollectionLastModifiedReader>(), TimeProvider.System);

        await controller.UpdateProfile(new Profile { Id = "65a1b2c3d4e5f60718293a4c", EnteredBy = Script, Store = new() { ["Default"] = new ProfileData { Timezone = Script } } });

        saved.Should().ContainSingle().Which.Store["Default"].Timezone.Should().Be("x");
        saved[0].EnteredBy.Should().Be("x");
    }

    [Fact]
    public async Task A_v3_profile_replace_stores_every_string_sanitized()
    {
        var saved = new List<Profile>();
        var writer = new Mock<IProfileWriteService>();
        writer
            .Setup(w => w.UpdateProfileAsync(It.IsAny<string>(), It.IsAny<Profile>(), It.IsAny<CancellationToken>()))
            .Callback<string, Profile, CancellationToken>((_, profile, _) => saved.Add(profile))
            .ReturnsAsync((string _, Profile profile, CancellationToken _) => new ProfileUpdate(profile, null));
        var controller = new V3.ProfileController(
            ProfileProjectionDoubles.Empty(), writer.Object, Processing,
            NullLogger<V3.ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>());

        WithContext(controller).Request.Body = new MemoryStream("""{"date":1700000000000}"""u8.ToArray());
        await controller.UpdateProfile("p1", new Profile { Id = "p1", EnteredBy = Script, Store = new() { ["Default"] = new ProfileData { Timezone = Script } } });

        saved.Should().ContainSingle().Which.Store["Default"].Timezone.Should().Be("x");
        saved[0].EnteredBy.Should().Be("x");
    }

    [Fact]
    public async Task A_socket_change_sanitizes_the_nested_members_it_names()
    {
        var stored = new DeviceStatus { Id = "5f0000000000000000000001", Device = "loop://x", Mills = 1_700_000_000_000, Pump = new PumpStatus { Model = "kept" } };
        DeviceStatus? saved = null;
        var service = new Mock<IDeviceStatusService>();
        service.Setup(s => s.GetDeviceStatusByIdAsync(stored.Id!, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        service
            .Setup(s => s.ReplaceDeviceStatusAsync(stored.Id!, It.IsAny<DeviceStatus>(), It.IsAny<CancellationToken>()))
            .Callback<string, DeviceStatus, CancellationToken>((_, record, _) => saved = record)
            .ReturnsAsync((string _, DeviceStatus record, CancellationToken _) => record);
        var collection = new DeviceStatusSocketCollection(service.Object, Processing);

        await collection.ChangeAsync(stored.Id!, JsonNode.Parse("""{"pump":{"model":"<script>alert(1)</script>x"},"extra":{"a":["<script>alert(1)</script>y"]}}""")!.AsObject(), [], CancellationToken.None);

        saved!.Pump!.Model.Should().Be("x");
        saved.ExtensionData!["extra"].GetRawText().Should().Be("""{"a":["y"]}""");
    }

    [Fact]
    public void A_walk_reaches_text_in_lists_objects_and_json_values_and_leaves_other_values()
    {
        var entry = new Entry { Type = "sgv", Scaled = Script, Meta = new() { ["list"] = new List<object> { Script, 5 }, ["array"] = new[] { Script, "ok" }, ["json"] = JsonDocument.Parse("""{"k":"<script>alert(1)</script>z","n":1}""").RootElement.Clone() } };

        Processing.PurifyDocument(entry);

        entry.Scaled.Should().Be("x");
        ((List<object>)entry.Meta!["list"]).Should().Equal("x", 5);
        ((string[])entry.Meta["array"]).Should().Equal("x", "ok");
        ((JsonElement)entry.Meta["json"]).GetRawText().Should().Be("""{"k":"z","n":1}""");
    }

    [Theory]
    [InlineData("a <")]
    [InlineData("<")]
    [InlineData("1 < 2 > 0")]
    public void A_bare_angle_bracket_is_kept(string text) => Processing.SanitizeHtml(text).Should().Be(text);

    [Theory]
    [InlineData("<!-- c -->t", "t")]
    [InlineData("</script>t", "t")]
    [InlineData("<?php x ?>t", "t")]
    public void Each_possible_markup_token_start_is_sanitized(string text, string expected) =>
        Processing.SanitizeHtml(text).Should().Be(expected);

    private static IDeviceStatusService DeviceStatuses(List<DeviceStatus> created)
    {
        var service = new Mock<IDeviceStatusService>();
        service
            .Setup(s => s.CreateDeviceStatusesAsync(It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DeviceStatus>, string?, WriteOrigin, CancellationToken>((statuses, _, _, _) => created.AddRange(statuses))
            .ReturnsAsync((IReadOnlyList<DeviceStatus> statuses, string? _, WriteOrigin _, CancellationToken _) => new BulkWrite<DeviceStatus>(statuses, 0));
        return service.Object;
    }

    private static IProfileWriteService ProfileWriter(List<Profile> created)
    {
        var writer = new Mock<IProfileWriteService>();
        writer
            .Setup(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Profile>, CancellationToken>((profiles, _) => created.AddRange(profiles))
            .ReturnsAsync((IEnumerable<Profile> profiles, CancellationToken _) => [.. profiles]);
        return writer.Object;
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static T WithContext<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }
}
