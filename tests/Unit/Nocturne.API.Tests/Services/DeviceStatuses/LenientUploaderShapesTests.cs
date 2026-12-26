using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Configuration;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.DeviceStatuses;

public class LenientUploaderShapesTests
{
    private static List<DeviceStatus> Read(string json) =>
        NightscoutJsonBody.ReadObjects<DeviceStatus>(JsonDocument.Parse(json).RootElement)!;

    [Fact]
    public void ABatchWithAStringUploader_IsReadWhole()
    {
        var batch = Read("""
            [
                { "device": "a", "uploader": { "name": "phone", "battery": 60 } },
                { "device": "b", "uploader": "GG-Host" }
            ]
            """);

        batch.Should().HaveCount(2);
        batch[1].Uploader!.Name.Should().Be("GG-Host");
        batch[1].Uploader!.Battery.Should().BeNull();
    }

    [Fact]
    public void AStringUploader_IsWrittenBackAsTheString()
    {
        var status = Read("""[{ "device": "b", "uploader": "GG-Host" }]""").Single();

        JsonDocument.Parse(JsonSerializer.Serialize(status)).RootElement
            .GetProperty("uploader").GetString().Should().Be("GG-Host");
    }

    [Fact]
    public void AnObjectUploader_IsStillWrittenAsAnObject()
    {
        var status = Read("""[{ "device": "b", "uploader": { "name": "phone", "battery": 60 } }]""").Single();

        var uploader = JsonDocument.Parse(JsonSerializer.Serialize(status)).RootElement.GetProperty("uploader");
        uploader.GetProperty("name").GetString().Should().Be("phone");
        uploader.GetProperty("battery").GetInt32().Should().Be(60);
    }

    [Fact]
    public void AStringUploader_SurvivesTheSnapshotsStoredExtras()
    {
        var sent = Read("""[{ "uploader": "GG-Host" }]""").Single();
        var stored = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            JsonSerializer.Serialize(UploadedExtras.OfUploader(sent)));

        var restored = new UploaderStatus { Name = sent.Uploader!.Name };
        UploadedExtras.RestoreUploader(new DeviceStatus { Uploader = restored }, stored);

        restored.SentAsName.Should().BeTrue();
        restored.ExtensionData.Should().BeNull();
    }

    [Fact]
    public void AStringUploader_IsStoredAsASingleTrueMarker() =>
        UploadedExtras.OfUploader(Read("""[{ "uploader": "GG-Host" }]""").Single())!
            .Values.Should().ContainSingle().Which.Should().Be(true);

    [Fact]
    public void AnUploaderWithNothingExtra_StoresNothing() =>
        UploadedExtras.OfUploader(new DeviceStatus { Uploader = new UploaderStatus { Name = "phone" } }).Should().BeNull();

    [Fact]
    public void AnObjectUploadersExtraKeys_RoundTripWithoutTheStringMarker()
    {
        var sent = Read("""[{ "uploader": { "name": "x", "voltagea": 296 } }]""").Single();
        var stored = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            JsonSerializer.Serialize(UploadedExtras.OfUploader(sent)));

        var restored = new UploaderStatus();
        UploadedExtras.RestoreUploader(new DeviceStatus { Uploader = restored }, stored);

        restored.SentAsName.Should().BeFalse();
        restored.ExtensionData!["voltagea"].GetInt32().Should().Be(296);
    }

    [Fact]
    public void ABatteryThatAV4EditGaveToANullUploader_IsRead()
    {
        var stored = UploadedExtras.OfUploader(Read("""[{ "uploader": null }]""").Single());
        var status = new DeviceStatus { Uploader = new UploaderStatus { Battery = 50 } };

        UploadedExtras.RestoreUploader(status, stored);

        (status.Uploader.SentAsNull, status.Uploader.Battery).Should().Be((false, 50));
    }

    /// <summary>A v4 client may store any value under any key of a snapshot's additional properties.</summary>
    [Theory]
    [InlineData("1.5")]
    [InlineData("\"x\"")]
    [InlineData("null")]
    public void AStoredBatteryMarkerThatIsNoWholeNumber_ReadsAsNoBattery(string stored)
    {
        var marker = UploadedExtras.OfUploader(new DeviceStatus { Uploader = new UploaderStatus { Battery = 1 }, UploaderBattery = 65 })!
            .Should().ContainSingle().Which.Key;
        var status = new DeviceStatus { Uploader = new UploaderStatus { Battery = 65 } };

        UploadedExtras.RestoreUploader(status, new() { [marker] = JsonDocument.Parse(stored).RootElement });

        (status.UploaderBattery, status.Uploader.Battery).Should().Be((65, null));
    }

    [Theory]
    [InlineData("\"81\"", 81)]
    [InlineData("81", 81)]
    [InlineData("81.5", 82)]
    [InlineData("\"\"", null)]
    [InlineData("null", null)]
    [InlineData("\"low\"", null)]
    public void ATopLevelUploaderBattery_ReadsAsAPercentageOrNone(string sent, int? expected)
    {
        var batch = Read($$"""[{ "device": "a", "uploaderBattery": {{sent}} }, { "device": "b" }]""");

        batch.Should().HaveCount(2);
        batch[0].UploaderBattery.Should().Be(expected);
    }
}
