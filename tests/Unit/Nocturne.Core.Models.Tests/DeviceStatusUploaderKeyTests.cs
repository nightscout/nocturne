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
    public void UploaderBattery_WithBothValues_ReadsTheFlattenedOne()
    {
        var status = new DeviceStatus { Uploader = new UploaderStatus { Battery = 1 }, UploaderBattery = 65 };

        status.UploaderBattery.Should().Be(65);
        status.Uploader!.Battery.Should().Be(1);
    }

    [Fact]
    public void UploaderBattery_SetWithoutAnUploader_LeavesTheUploaderAbsent()
    {
        var status = new DeviceStatus { UploaderBattery = 65 };

        status.Uploader.Should().BeNull();
        status.UploaderBattery.Should().Be(65);
    }

    [Fact]
    public void UploaderSnapshot_AssumesAnUploaderKey() =>
        new UploaderSnapshot().HasUploaderBlock.Should().BeTrue();
}
