using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class DeviceStatusUploaderKeyTests
{
    [Theory]
    [InlineData("""{"device":"d","uploaderBattery":65}""", false)]
    [InlineData("""{"device":"d","uploader":{"battery":65}}""", true)]
    [InlineData("""{"device":"d","uploader":null}""", true)]
    [InlineData("""{"device":"d"}""", false)]
    public void HasUploaderKey_IsWhetherTheUploadNamedAnUploader(string json, bool expected) =>
        JsonSerializer.Deserialize<DeviceStatus>(json)!.HasUploaderKey.Should().Be(expected);

    [Theory]
    [InlineData("""{"uploaderBattery":65,"uploader":{}}""")]
    [InlineData("""{"uploader":{},"uploaderBattery":65}""")]
    [InlineData("""{"uploaderBattery":65,"uploader":null}""")]
    [InlineData("""{"uploader":null,"uploaderBattery":65}""")]
    [InlineData("""{"uploaderBattery":65}""")]
    [InlineData("""{"uploaderBattery":65,"uploader":{"name":"phone"}}""")]
    [InlineData("""{"uploader":{"name":"phone"},"uploaderBattery":65}""")]
    public void UploaderBattery_SurvivesAnyOrderAndAnEmptyOrNullUploader(string json) =>
        JsonSerializer.Deserialize<DeviceStatus>(json)!.UploaderBattery.Should().Be(65);

    [Fact]
    public void UploaderBattery_AfterAnUploader_KeepsTheRestOfIt()
    {
        var status = JsonSerializer.Deserialize<DeviceStatus>(
            """{"uploader":{"name":"phone","battery":1},"uploaderBattery":65}""")!;

        status.Uploader!.Name.Should().Be("phone");
        status.Uploader.Battery.Should().Be(1);
         status.UploaderBattery.Should().Be(65);
    }

    [Fact]
    public void UploaderBattery_WithoutAnUploaderKey_LeavesTheUploaderAbsent()
    {
        var status = JsonSerializer.Deserialize<DeviceStatus>("""{"uploaderBattery":65}""")!;

        status.Uploader.Should().BeNull();
        status.HasUploaderKey.Should().BeFalse();
    }

    [Fact]
    public void UploaderBattery_WithoutAFlattenedValue_ReadsTheNestedBattery() =>
        JsonSerializer.Deserialize<DeviceStatus>("""{"uploader":{"battery":42}}""")!
            .UploaderBattery.Should().Be(42);

    [Fact]
    public void Serialising_KeepsTheKeysAsSent()
    {
        var status = JsonSerializer.Deserialize<DeviceStatus>("""{"uploaderBattery":65,"uploader":{}}""")!;

        var json = JsonSerializer.SerializeToElement(status);

        json.GetProperty("uploaderBattery").GetInt32().Should().Be(65);
        json.GetProperty("uploader").TryGetProperty("battery", out var nested).Should().BeTrue();
        nested.ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void UploaderSnapshot_AssumesAnUploaderKey() =>
        new UploaderSnapshot().HasUploaderBlock.Should().BeTrue();
}
