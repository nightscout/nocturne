using Nocturne.Core.Models.Queries;
using Nocturne.Core.Contracts;
using Nocturne.API.Tests.Controllers.V3;
using Nocturne.API.Services.Health;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Xunit;
using LegacyV1 = Nocturne.API.Controllers.V1;
using LegacyV3 = Nocturne.API.Controllers.V3;

namespace Nocturne.API.Tests.Controllers;

/// <summary>
/// A legacy POST reads its body the way the formatter binds a PUT: numbers may arrive as strings,
/// property names in any case, and one document or an array. v3, a profile and a food refuse a value that cannot be
/// read; the other v1 collections leave it out, since an uploader sends a refused batch again for ever.
/// </summary>
[Trait("Category", "Unit")]
public class LegacyPostBodyTests
{
    private const string Millis = "\"1700000000000\"";

    private sealed record Handler(
        string Single,
        string Malformed,
        Func<string, Task<IActionResult>> Post,
        Func<int> Count,
        Func<bool> Bound);

    public static TheoryData<string> Handlers =>
    [
        "v1 treatments",
        "v1 food",
        "v1 profile",
        "v1 devicestatus",
        "v1 activity",
        "v1 entries",
        "v3 food",
        "v3 profile",
        "v3 settings",
        "v3 devicestatus",
    ];

    /// <summary>The handlers that refuse a document for one value that cannot be read.</summary>
    public static TheoryData<string> Strict => ["v1 food", "v1 profile", "v3 food", "v3 profile", "v3 settings", "v3 devicestatus"];

    public static TheoryData<string> Lenient => ["v1 treatments", "v1 devicestatus", "v1 activity", "v1 entries"];

    [Theory]
    [MemberData(nameof(Handlers))]
    public async Task A_document_with_string_numbers_and_mixed_case_names_is_accepted(string name)
    {
        var handler = Build(name);

        var result = await handler.Post(handler.Single);

        StatusOf(result).Should().BeLessThan(300);
        handler.Count().Should().Be(1);
        handler.Bound().Should().BeTrue("the string numbers bind to typed values");
    }

    [Theory]
    [MemberData(nameof(Handlers))]
    public async Task An_array_of_such_documents_is_accepted(string name)
    {
        var handler = Build(name);

        var result = await handler.Post($"[{handler.Single},{handler.Single}]");

        StatusOf(result).Should().BeLessThan(300);
        handler.Count().Should().Be(2);
        handler.Bound().Should().BeTrue("the string numbers bind to typed values");
    }

    [Theory]
    [MemberData(nameof(Strict))]
    public async Task A_document_that_does_not_fit_its_model_is_a_bad_request(string name)
    {
        var handler = Build(name);

        var result = await handler.Post(handler.Malformed);

        StatusOf(result).Should().Be(400);
        handler.Count().Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Strict))]
    public async Task One_bad_document_refuses_the_whole_array(string name)
    {
        var handler = Build(name);

        var result = await handler.Post($"[{handler.Single},{handler.Malformed}]");

        StatusOf(result).Should().Be(400);
        handler.Count().Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Lenient))]
    public async Task A_v1_upload_keeps_every_record_of_a_batch_with_one_value_that_cannot_be_read(string name)
    {
        var handler = Build(name);

        var result = await handler.Post($"[{handler.Single},{handler.Malformed},{handler.Single}]");

        StatusOf(result).Should().BeLessThan(300);
        handler.Count().Should().Be(3);
    }

    [Theory]
    [MemberData(nameof(Lenient))]
    public async Task An_element_that_is_no_document_still_refuses_a_v1_upload(string name)
    {
        var handler = Build(name);

        var result = await handler.Post($"[{handler.Single},5]");

        StatusOf(result).Should().Be(400);
        handler.Count().Should().Be(0);
    }

    [Theory]
    [InlineData("v1 food", "\"bad\"")]
    [InlineData("v1 profile", "\"bad\"")]
    [InlineData("v1 devicestatus", "\"bad\"")]
    [InlineData("v1 activity", "\"bad\"")]
    [InlineData("v1 activity", "\"65a1b2c3d4e5f60718293a4\"")]
    [InlineData("v1 activity", "\"65a1b2c3d4e5f60718293a4g\"")]
    [InlineData("v1 activity", "\"\\ud800\"")]
    [InlineData("v1 food", "\" \"")]
    [InlineData("v1 activity", "5")]
    [InlineData("v1 activity", "{\"a\":1}")]
    public async Task An_id_that_is_none_refuses_the_upload(string name, string id)
    {
        var handler = Build(name);

        var result = await handler.Post($"[{handler.Single},{handler.Single.Insert(1, $"\"_id\":{id},")}]");

        var refusal = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        JsonSerializer.SerializeToElement(refusal.Value).GetProperty("message").GetString().Should().Be("Invalid _id format");
        handler.Count().Should().Be(0);
    }

    [Fact]
    public async Task An_id_named_in_another_case_is_checked_too() =>
        StatusOf(await Build("v1 food").Post("""{"_ID":"bad","name":"Apple"}""")).Should().Be(400);

    [Theory]
    [InlineData("v1 food", "\"65A1b2c3d4e5f60718293a4c\"")]
    [InlineData("v1 food", "\"0191f3a2-7b1c-7def-8a90-123456789abc\"")]
    [InlineData("v1 food", "null")]
    [InlineData("v1 activity", "\"\"")]
    [InlineData("v1 profile", "\"65a1b2c3d4e5f60718293a4c\"")]
    [InlineData("v1 devicestatus", "\"65a1b2c3d4e5f60718293a4c\"")]
    [InlineData("v1 activity", "\"0191f3a2-7b1c-7def-8a90-123456789abc\"")]
    [InlineData("v1 treatments", "\"bad\"")]
    [InlineData("v1 treatments", "5")]
    [InlineData("v1 entries", "\"9F0E1D2C-3B4A-4958-8677-A6B5C4D3E2F1\"")]
    public async Task An_id_the_collection_takes_is_stored(string name, string id)
    {
        var handler = Build(name);

        var result = await handler.Post(handler.Single.Insert(1, $"\"_id\":{id},"));

        StatusOf(result).Should().BeLessThan(300);
        handler.Count().Should().Be(1);
    }

    [Fact]
    public async Task Treatment_numbers_sent_as_strings_are_stored_as_numbers()
    {
        var created = new List<Treatment>();

        var result = await Treatments(created).CreateTreatments(Json(
            """{"eventType":"Meal Bolus","created_at":"2026-09-30T01:00:00.000Z","carbs":"30","insulin":"2.00"}"""));

        result.Result.Should().BeOfType<OkObjectResult>();
        var treatment = created.Should().ContainSingle().Subject;
        treatment.Carbs.Should().Be(30);
        treatment.Insulin.Should().Be(2);
    }

    [Fact]
    public async Task A_v3_food_update_with_a_document_that_does_not_fit_is_a_bad_request()
    {
        var controller = WithContext(new LegacyV3.FoodController(
            FoodRepository([]), Mock.Of<IFoodService>(), Mock.Of<IDocumentProcessingService>(), NullLogger<LegacyV3.FoodController>.Instance));

        var result = await V3Pipeline.AnswerAsync(() => controller.UpdateFood("x", Json("""{"Name":"Apple","Carbs":"abc","date":1700000000000}""")));

        StatusOf(result).Should().Be(400);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("[1]")]
    [InlineData("[{\"app\":\"AAPS\",\"device\":\"d\"},null]")]
    public async Task A_v3_devicestatus_array_with_an_element_that_is_not_an_object_is_a_bad_request(string body)
    {
        var handler = Build("v3 devicestatus");

        var result = await handler.Post(body);

        StatusOf(result).Should().Be(400);
        handler.Count().Should().Be(0);
    }

    private static int StatusOf(IActionResult result) => result switch
    {
        ObjectResult { StatusCode: { } code } => code,
        StatusCodeResult status => status.StatusCode,
        _ => 200,
    };

    private static IActionResult Unwrap<T>(ActionResult<T> result) =>
        result.Result ?? new OkObjectResult(result.Value);

    private static Handler Build(string name) => name switch
    {
        "v1 treatments" => TreatmentsHandler(),
        "v1 food" => V1FoodHandler(),
        "v1 profile" => V1ProfileHandler(),
        "v1 devicestatus" or "v3 devicestatus" => DeviceStatusHandler(name),
        "v1 activity" => ActivityHandler(),
        "v1 entries" => EntriesHandler(),
        "v3 food" => V3FoodHandler(),
        "v3 profile" => V3ProfileHandler(),
        "v3 settings" => SettingsHandler(),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static Handler TreatmentsHandler()
    {
        var created = new List<Treatment>();
        var controller = Treatments(created);
        return new Handler(
            """{"EventType":"Meal Bolus","Created_At":"2026-09-30T01:00:00.000Z","Carbs":"30"}""",
            """{"EventType":"Meal Bolus","Carbs":"abc"}""",
            async body => Unwrap(await controller.CreateTreatments(Json(body))),
            () => created.Count,
            () => created.All(t => t.Carbs == 30));
    }

    private static Handler V1FoodHandler()
    {
        var foods = new List<Food>();
        var controller = WithContext(new LegacyV1.FoodController(FoodRepository(foods), FoodServices.Over(FoodRepository(foods)), new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance), NullLogger<LegacyV1.FoodController>.Instance));
        return new Handler(
            """{"Name":"Apple","Carbs":"12"}""",
            """{"Name":"Apple","Carbs":"abc"}""",
            async body => Unwrap(await controller.CreateFood(Json(body))),
            () => foods.Count,
            () => foods.All(f => f.Carbs == 12));
    }

    private static Handler V3FoodHandler()
    {
        var foods = new List<Food>();
        var controller = WithContext(new LegacyV3.FoodController(
            FoodRepository(foods), FoodServices.Over(FoodRepository(foods)), Mock.Of<IDocumentProcessingService>(), NullLogger<LegacyV3.FoodController>.Instance));
        return new Handler(
            """{"Name":"Apple","Carbs":"12","date":1700000000000}""",
            """{"Name":"Apple","Carbs":"abc","date":1700000000000}""",
            async body => await V3Pipeline.AnswerAsync(() => controller.CreateFood(Json(body))),
            () => foods.Count,
            () => foods.All(f => f.Carbs == 12));
    }

    private static Handler V1ProfileHandler()
    {
        var profiles = new List<Profile>();
        var controller = WithContext(new LegacyV1.ProfileController(
            Mock.Of<IProfileProjectionService>(), ProfileWriter(profiles), Mock.Of<IDocumentProcessingService>(), NullLogger<LegacyV1.ProfileController>.Instance,
            Mock.Of<ICollectionLastModifiedReader>(), TimeProvider.System));
        return new Handler(
            $$"""{"DefaultProfile":"Default","Mills":{{Millis}}}""",
            """{"DefaultProfile":"Default","Store":"x"}""",
            async body => Unwrap(await controller.CreateProfiles(Json(body))),
            () => profiles.Count,
            () => profiles.All(p => p.Mills == 1700000000000));
    }

    private static Handler V3ProfileHandler()
    {
        var profiles = new List<Profile>();
        var controller = WithContext(new LegacyV3.ProfileController(
            Mock.Of<IProfileProjectionService>(),
            ProfileWriter(profiles),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<LegacyV3.ProfileController>.Instance,
            Mock.Of<ICollectionLastModifiedReader>()));
        return new Handler(
            $$"""{"DefaultProfile":"Default","Mills":{{Millis}}}""",
            """{"DefaultProfile":"Default","Store":"x"}""",
            async body => await V3Pipeline.AnswerAsync(() => controller.CreateProfile(Json(body))),
            () => profiles.Count,
            () => profiles.All(p => p.Mills == 1700000000000));
    }

    private static Handler SettingsHandler()
    {
        var settings = new List<Settings>();
        var repository = new Mock<ISettingsRepository>();
        repository
            .Setup(r => r.CreateSettingsAsync(It.IsAny<IEnumerable<Settings>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Settings>, CancellationToken>((s, _) => settings.AddRange(s))
            .ReturnsAsync((IEnumerable<Settings> s, CancellationToken _) => s);
        repository.Setup(r => r.GetSettingsTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var controller = WithContext(new LegacyV3.SettingsController(
            repository.Object, Mock.Of<IDocumentProcessingService>(), NullLogger<LegacyV3.SettingsController>.Instance));
        return new Handler(
            $$"""{"Key":"units","Mills":{{Millis}},"app":"it","date":1700000000000}""",
            """{"Key":"units","Mills":"abc","app":"it","date":1700000000000}""",
            async body => await V3Pipeline.AnswerAsync(() => controller.CreateSettings(Json(body))),
            () => settings.Count,
            () => settings.All(s => s.Mills == 1700000000000));
    }

    private static Handler ActivityHandler()
    {
        var activities = new List<Activity>();
        var service = new Mock<IActivityService>();
        service
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Activity>, WriteOrigin, CancellationToken>((a, _, _) => activities.AddRange(a))
            .ReturnsAsync([]);
        var decomposer = new Mock<IActivityDecomposer>();
        decomposer.Setup(d => d.RequiredWriteScope(It.IsAny<Activity>())).Returns(Scope.TreatmentsReadWrite);
        var controller = WithContext(new LegacyV1.ActivityController(
            service.Object, decomposer.Object, NullLogger<LegacyV1.ActivityController>.Instance,
            TimeProvider.System));
        controller.HttpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string> { Scope.TreatmentsReadWrite };
        return new Handler(
            $$"""{"Type":"walk","Duration":"30","Mills":{{Millis}}}""",
            """{"Type":"walk","Duration":"abc"}""",
            async body => Unwrap(await controller.CreateActivities(Json(body))),
            () => activities.Count,
            () => activities.All(a => a.Duration == 30));
    }

    private static Handler EntriesHandler()
    {
        var entries = new List<Entry>();
        var service = new Mock<IEntryService>();
        service
            .Setup(s => s.UpsertUploadAsync(
                It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<Entry>, string?, CancellationToken>((processed, _, _) => entries.AddRange(processed))
            .ReturnsAsync((IReadOnlyList<Entry> processed, string? _, CancellationToken _) =>
                new EntryUploadResult(processed));
        var controller = WithContext(new LegacyV1.EntriesController(
            service.Object,
            Mock.Of<IDocumentProcessingService>(),
            TimeProvider.System,
            NullLogger<LegacyV1.EntriesController>.Instance));
        return new Handler(
            $$"""{"Type":"sgv","Sgv":"120","Mills":{{Millis}}}""",
            $$"""{"Type":"sgv","Sgv":"120","Mills":{{Millis}},"meta":[]}""",
            async body => Unwrap(await controller.CreateEntries(Json(body))),
            () => entries.Count,
            () => entries.All(e => e.Sgv == 120));
    }

    private static Handler DeviceStatusHandler(string name)
    {
        var statuses = new List<DeviceStatus>();
        var deviceStatuses = new Mock<IDeviceStatusService>();
        deviceStatuses
            .Setup(s => s.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DeviceStatus>, string?, WriteOrigin, CancellationToken>((created, _, _, _) => statuses.AddRange(created))
            .ReturnsAsync((IReadOnlyList<DeviceStatus> created, string? _, WriteOrigin _, CancellationToken _) =>
                new BulkWrite<DeviceStatus>(created, 0));
        deviceStatuses
            .Setup(s => s.GetDeviceStatusesAsync(
                It.IsAny<FindQuery>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<ReadSortField>()))
            .ReturnsAsync([]);
        var single = $$"""{"app":"AAPS","Device":"openaps://phone","Mills":{{Millis}}}""";
        var malformed = """{"app":"AAPS","Device":"openaps://phone","Mills":"abc"}""";

        if (name == "v1 devicestatus")
        {
            var v1 = WithContext(new LegacyV1.DeviceStatusController(
                deviceStatuses.Object,
                Mock.Of<IDocumentProcessingService>(),
                TimeProvider.System,
                NullLogger<LegacyV1.DeviceStatusController>.Instance));
            return new Handler(single, malformed, async body => Unwrap(await v1.CreateDeviceStatus(Json(body))), () => statuses.Count, () => statuses.All(s => s.Device == "openaps://phone"));
        }

        var v3 = WithContext(new LegacyV3.DeviceStatusController(
            deviceStatuses.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            NullLogger<LegacyV3.DeviceStatusController>.Instance));
        return new Handler(single, malformed, async body => await V3Pipeline.AnswerAsync(() => v3.CreateDeviceStatus(Json(body))), () => statuses.Count, () => statuses.All(s => s.Device == "openaps://phone"));
    }

    private static LegacyV1.TreatmentsController Treatments(List<Treatment> created)
    {
        var service = new Mock<ITreatmentService>();
        service
            .Setup(s => s.FindSameEventIdsAsync(It.IsAny<IReadOnlyCollection<Treatment>>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Treatment, string>());
        service
            .Setup(s => s.CreateV1TreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Treatment>, WriteOrigin, bool, CancellationToken>((t, _, _, _) => created.AddRange(t))
            .ReturnsAsync((IEnumerable<Treatment> t, WriteOrigin _, bool _, CancellationToken _) => new BulkWrite<Treatment>(t.ToList(), 0));
        return WithContext(new LegacyV1.TreatmentsController(
            service.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            TimeProvider.System,
            NullLogger<LegacyV1.TreatmentsController>.Instance));
    }

    private static IFoodRepository FoodRepository(List<Food> foods)
    {
        var repository = new Mock<IFoodRepository>();
        repository
            .Setup(r => r.CreateFoodAsync(It.IsAny<IEnumerable<Food>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Food>, WriteOrigin, CancellationToken>((f, _, _) => foods.AddRange(f))
            .ReturnsAsync((IEnumerable<Food> f, WriteOrigin _, CancellationToken _) => f);
        return repository.Object;
    }

    private static IProfileWriteService ProfileWriter(List<Profile> profiles)
    {
        var writer = new Mock<IProfileWriteService>();
        writer
            .Setup(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Profile>, CancellationToken>((p, _) => profiles.AddRange(p))
            .ReturnsAsync((IEnumerable<Profile> p, CancellationToken _) => [.. p]);
        return writer.Object;
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static T WithContext<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }
}
