using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// A V3 read or write of a document that was deleted answers 410 <c>{"status": 410}</c>, whoever
/// deleted it, and one of a document never stored answers 404, as Nightscout v15.0.9 does.
/// </summary>
[Trait("Category", "Unit")]
public class BaseV3ControllerDeletedDocumentTests
{
    private static readonly IReadOnlyList<StoredTombstone> DeletedByUser =
        [new StoredTombstone("boluses", Guid.NewGuid(), null, DeletedByUser: true)];

    private static readonly IReadOnlyList<StoredTombstone> DeletedBySystem =
        [new StoredTombstone("sensor_glucose", Guid.NewGuid(), null, DeletedByUser: false)];

    private static T WithContext<T>(T controller)
        where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private static void ShouldBeGone(IActionResult result)
    {
        var response = result.Should().BeAssignableTo<ObjectResult>().Subject;
        response.StatusCode.Should().Be(StatusCodes.Status410Gone);
        JsonSerializer.Serialize(response.Value).Should().Be("""{"status":410}""");
    }

    private static void ShouldBeNotFound(IActionResult result) =>
        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);

    private static void ShouldBeNotFound(IActionResult result, string message, string? description)
    {
        var response = result.Should().BeAssignableTo<ObjectResult>().Subject;
        response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        var body = JsonSerializer.SerializeToNode(response.Value)!.AsObject();
        body["message"]!.GetValue<string>().Should().Be(message);
        body["description"]?.GetValue<string>().Should().Be(description);
        body.ContainsKey("description").Should().Be(description is not null);
    }

    private static ITombstoneStore NothingStored()
    {
        var store = new Mock<ITombstoneStore>();
        store.Setup(s => s.DeleteAsync(
                It.IsAny<V3Collection>(), It.IsAny<bool>(),
                It.IsAny<Func<CancellationToken, Task<bool>>>(),
                It.IsAny<Func<CancellationToken, Task<IReadOnlyList<StoredTombstone>>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        return store.Object;
    }

    private static DeviceStatusController DeviceStatuses(IReadOnlyList<StoredTombstone> tombstones)
    {
        var service = new Mock<IDeviceStatusService>();
        service.Setup(s => s.GetDeviceStatusTombstonesAsync("d1", It.IsAny<CancellationToken>())).ReturnsAsync(tombstones);
        return WithContext(new DeviceStatusController(
            service.Object, Mock.Of<IDocumentProcessingService>(), NullLogger<DeviceStatusController>.Instance));
    }

    private static FoodController Foods(IReadOnlyList<StoredTombstone> tombstones)
    {
        var foods = new Mock<IFoodRepository>();
        foods.Setup(s => s.GetFoodTombstonesAsync("f1", It.IsAny<CancellationToken>())).ReturnsAsync(tombstones);
        return WithContext(new FoodController(
            foods.Object, Mock.Of<IFoodService>(), Mock.Of<IDocumentProcessingService>(), NullLogger<FoodController>.Instance));
    }

    private static ProfileController Profiles(IReadOnlyList<StoredTombstone> tombstones)
    {
        var profiles = new Mock<IProfileProjectionService>();
        profiles.Setup(s => s.GetProfileTombstonesAsync("p1", It.IsAny<CancellationToken>())).ReturnsAsync(tombstones);
        return WithContext(new ProfileController(
            profiles.Object, Mock.Of<IProfileWriteService>(), Mock.Of<IDocumentProcessingService>(),
            NullLogger<ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>()));
    }

    private static TreatmentsController Treatments(IReadOnlyList<StoredTombstone> tombstones)
    {
        var service = new Mock<ITreatmentService>();
        service.Setup(s => s.GetTreatmentTombstonesAsync("t1", It.IsAny<CancellationToken>())).ReturnsAsync(tombstones);
        return WithContext(new TreatmentsController(
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance), service.Object, NullLogger<TreatmentsController>.Instance));
    }

    private static EntriesController Entries(IReadOnlyList<StoredTombstone> tombstones)
    {
        var service = new Mock<IEntryService>();
        service.Setup(s => s.GetEntryTombstonesAsync("e1", It.IsAny<CancellationToken>())).ReturnsAsync(tombstones);
        return WithContext(new EntriesController(
            Mock.Of<IDocumentProcessingService>(), service.Object, NullLogger<EntriesController>.Instance));
    }

    [Fact]
    public async Task Get_ADocumentTheUserDeleted_IsGone() =>
        ShouldBeGone((await Treatments(DeletedByUser).GetTreatment("t1")).Result!);

    [Fact]
    public async Task Get_ADocumentTheSystemDeleted_IsGone() =>
        ShouldBeGone((await Entries(DeletedBySystem).GetEntry("e1")).Result!);

    [Fact]
    public async Task Get_ADocumentNeverStored_IsNotFound() =>
        ShouldBeNotFound((await Treatments([]).GetTreatment("t1")).Result!);

    [Fact]
    public async Task Put_ADeletedDocument_IsGone() =>
        ShouldBeGone(await PutTreatmentAsync(DeletedByUser));

    [Fact]
    public async Task Put_ADocumentNeverStored_WithoutADate_IsRefused() =>
        (await PutTreatmentAsync([])).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);

    private static Task<ActionResult> PutTreatmentAsync(IReadOnlyList<StoredTombstone> tombstones)
    {
        var controller = Treatments(tombstones);
        controller.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { notes = "x" }));
        return controller.UpdateTreatment("t1", new Treatment { Notes = "x" });
    }

    [Fact]
    public async Task Patch_ADeletedDocument_IsGone() =>
        ShouldBeGone(await Entries(DeletedBySystem).PatchEntry("e1", JsonSerializer.SerializeToElement(new { sgv = 100 })));

    [Fact]
    public async Task Get_ADeletedDeviceStatus_IsGone() =>
        ShouldBeGone(await DeviceStatuses(DeletedByUser).GetDeviceStatusById("d1"));

    [Fact]
    public async Task Get_ADeletedFood_IsGone() =>
        ShouldBeGone(await Foods(DeletedByUser).GetFoodById("f1"));

    [Fact]
    public async Task Get_ADeletedProfile_IsGone() =>
        ShouldBeGone(await Profiles(DeletedByUser).GetProfileById("p1"));

    [Fact]
    public async Task NeverStored_TreatmentReadAndDelete_NameTheTreatment()
    {
        ShouldBeNotFound(
            (await Treatments([]).GetTreatment("t1")).Result!, "Treatment not found", "No treatment found with ID: t1");
        ShouldBeNotFound(
            await Treatments([]).DeleteTreatment("t1", null, NothingStored()), "Treatment not found", "No treatment found with ID: t1");
    }

    [Fact]
    public async Task NeverStored_EntryReadAndDelete_NameTheEntry()
    {
        ShouldBeNotFound((await Entries([]).GetEntry("e1")).Result!, "Entry not found", "No entry found with ID: e1");
        ShouldBeNotFound(await Entries([]).DeleteEntry("e1", null, NothingStored()), "Entry not found", "No entry found with ID: e1");
    }

    [Fact]
    public async Task NeverStored_DeviceStatusReadAndDelete_NameTheDeviceStatus()
    {
        ShouldBeNotFound(await DeviceStatuses([]).GetDeviceStatusById("d1"), "Device status not found", null);
        ShouldBeNotFound(
            await DeviceStatuses([]).DeleteDeviceStatus("d1", null, NothingStored()),
            "Device status not found", "Device status with ID 'd1' was not found");
    }

    [Fact]
    public async Task NeverStored_FoodReadAndDelete_NameTheFood()
    {
        ShouldBeNotFound(await Foods([]).GetFoodById("f1"), "Food not found", "Food with ID 'f1' was not found");
        ShouldBeNotFound(await Foods([]).DeleteFood("f1", null, NothingStored()), "Food not found", "Food with ID 'f1' was not found");
    }

    [Fact]
    public async Task NeverStored_ProfileReadAndDelete_NameTheProfile()
    {
        ShouldBeNotFound(await Profiles([]).GetProfileById("p1"), "Profile not found", "Profile with ID 'p1' was not found");
        ShouldBeNotFound(
            await Profiles([]).DeleteProfile("p1", null, NothingStored()),
            "Profile not found", "Profile with ID 'p1' was not found");
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData(null, false)]
    [InlineData("TRUE", false)]
    [InlineData("1", false)]
    [InlineData("false", false)]
    public async Task Delete_ErasesOnlyForTheExactStringTrue(string? permanent, bool erases)
    {
        var store = new Mock<ITombstoneStore>();
        store.Setup(s => s.DeleteAsync(
                It.IsAny<V3Collection>(), It.IsAny<bool>(),
                It.IsAny<Func<CancellationToken, Task<bool>>>(),
                It.IsAny<Func<CancellationToken, Task<IReadOnlyList<StoredTombstone>>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await Treatments([]).DeleteTreatment("t1", permanent, store.Object);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status200OK);
        store.Verify(s => s.DeleteAsync(
            V3Collection.Treatments, erases,
            It.IsAny<Func<CancellationToken, Task<bool>>>(),
            It.IsAny<Func<CancellationToken, Task<IReadOnlyList<StoredTombstone>>>>(),
            It.IsAny<CancellationToken>()));
    }
}
