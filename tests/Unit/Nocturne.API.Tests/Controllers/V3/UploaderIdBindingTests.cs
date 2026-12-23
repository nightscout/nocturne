using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Platform;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// A v3 create body names its identity with <c>_id</c>; an uploader's own <c>id</c> stays a plain
/// field, as on legacy Nightscout, whichever key comes first.
/// </summary>
[Trait("Category", "Unit")]
public class UploaderIdBindingTests
{
    private const string ObjectId = "6ab400000000000000000001";
    private const string UploaderId = "B5E5A1C2-0000-4000-8000-000000000001";

    public static TheoryData<string> KeyOrders => new()
    {
        $$"""{"_id":"{{ObjectId}}","id":"{{UploaderId}}"}""",
        $$"""{"id":"{{UploaderId}}","_id":"{{ObjectId}}"}""",
    };

    [Theory]
    [MemberData(nameof(KeyOrders))]
    public async Task A_devicestatus_is_identified_by_its_object_id(string ids)
    {
        var created = new List<DeviceStatus>();
        var deviceStatuses = new Mock<IDeviceStatusService>();
        deviceStatuses
            .Setup(s => s.CreateDeviceStatusesAsync(
                It.IsAny<IReadOnlyList<DeviceStatus>>(), It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<DeviceStatus>, string?, WriteOrigin, CancellationToken>((statuses, _, _, _) => created.AddRange(statuses))
            .ReturnsAsync((IReadOnlyList<DeviceStatus> statuses, string? _, WriteOrigin _, CancellationToken _) =>
                new BulkWrite<DeviceStatus>(statuses, 0));
        var controller = WithContext(new DeviceStatusController(
            deviceStatuses.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            NullLogger<DeviceStatusController>.Instance));

        await controller.CreateDeviceStatus(Body(ids, """ "app":"AAPS","device":"openaps://phone" """));

        var status = created.Should().ContainSingle().Subject;
        status.Id.Should().Be(ObjectId);
        status.ExtensionData!["id"].GetString().Should().Be(UploaderId);
    }

    [Theory]
    [MemberData(nameof(KeyOrders))]
    public async Task A_settings_record_is_identified_by_its_key_alone(string ids)
    {
        var created = new List<Settings>();
        var repository = new Mock<ISettingsRepository>();
        repository
            .Setup(r => r.CreateSettingsAsync(It.IsAny<IEnumerable<Settings>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Settings>, CancellationToken>((s, _) => created.AddRange(s))
            .ReturnsAsync((IEnumerable<Settings> s, CancellationToken _) => s);
        repository.Setup(r => r.GetSettingsTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var controller = WithContext(new SettingsController(
            repository.Object,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<SettingsController>.Instance));

        await controller.CreateSettings(Body(ids, """ "key":"units","app":"it","date":1792481008798 """));

        var settings = created.Should().ContainSingle().Subject;
        (settings.Key, settings.Id).Should().Be(("units", null), "an _id beside the name of the document is another document's");
    }

    [Theory]
    [MemberData(nameof(KeyOrders))]
    public async Task A_profile_is_identified_by_its_object_id(string ids)
    {
        var created = new List<Profile>();
        var writeService = new Mock<IProfileWriteService>();
        writeService
            .Setup(w => w.CreateProfilesAsync(It.IsAny<IEnumerable<Profile>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Profile>, CancellationToken>((p, _) => created.AddRange(p))
            .ReturnsAsync((IEnumerable<Profile> p, CancellationToken _) => [.. p]);
        var controller = WithContext(new ProfileController(
            ProfileProjectionDoubles.Empty(),
            writeService.Object,
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>()));

        await controller.CreateProfile(Body(ids, """ "defaultProfile":"Default" """));

        created.Should().ContainSingle().Which.Id.Should().Be(ObjectId);
    }

    private static JsonElement Body(string ids, string fields) =>
        JsonDocument.Parse(ids.TrimEnd('}') + "," + fields + "}").RootElement.Clone();

    private static T WithContext<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }
}
