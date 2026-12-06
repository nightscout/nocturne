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
    public void UploaderBattery_FillsTheUploaderWithoutNamingIt()
    {
        var status = JsonSerializer.Deserialize<DeviceStatus>("""{"uploaderBattery":65}""")!;

        status.Uploader!.Battery.Should().Be(65);
        status.UploaderBattery.Should().Be(65);
    }

    [Fact]
    public void UploaderBattery_AfterAnUploader_KeepsTheRestOfIt()
    {
        var status = JsonSerializer.Deserialize<DeviceStatus>(
            """{"uploader":{"name":"phone","battery":1},"uploaderBattery":65}""")!;

        status.Uploader!.Name.Should().Be("phone");
    }

    [Fact]
    public void UploaderSnapshot_AssumesAnUploaderKey() =>
        new UploaderSnapshot().HasUploaderBlock.Should().BeTrue();
}
