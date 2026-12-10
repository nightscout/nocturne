using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class UploaderStatusConverterTests
{
    private static DeviceStatus Read(string uploader) =>
        JsonSerializer.Deserialize<DeviceStatus>($$"""{"device":"d","uploader":{{uploader}}}""")!;

    [Fact]
    public void AString_ReadsAsAnUploaderHoldingOnlyItsName()
    {
        var uploader = Read("\"GG-Host\"").Uploader!;

        uploader.Name.Should().Be("GG-Host");
        uploader.SentAsName.Should().BeTrue();
        uploader.Battery.Should().BeNull();
    }

    [Fact]
    public void ANumber_ReadsAsItsTextInTheName()
    {
        var uploader = Read("12").Uploader!;

        uploader.Name.Should().Be("12");
        uploader.SentAsName.Should().BeTrue();
    }

    [Fact]
    public void AnObject_ReadsAsAnObject()
    {
        var uploader = Read("""{"name":"phone","battery":"81"}""").Uploader!;

        uploader.Name.Should().Be("phone");
        uploader.Battery.Should().Be(81);
        uploader.SentAsName.Should().BeFalse();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[1,2]")]
    public void NullAndAnArray_ReadAsNoUploaderButStillNameTheKey(string uploader)
    {
        var status = Read(uploader);

        status.Uploader.Should().BeNull();
        status.HasUploaderKey.Should().BeTrue();
    }

    [Fact]
    public void AStringUploader_WritesAsAString() =>
        JsonDocument.Parse(JsonSerializer.Serialize(Read("\"GG-Host\"")))
            .RootElement.GetProperty("uploader").GetString().Should().Be("GG-Host");

    [Fact]
    public void AnObjectUploader_WritesAsAnObject() =>
        JsonDocument.Parse(JsonSerializer.Serialize(Read("""{"name":"phone"}""")))
            .RootElement.GetProperty("uploader").GetProperty("name").GetString().Should().Be("phone");

    [Fact]
    public void ANullUploader_WritesAsNull() =>
        JsonDocument.Parse(JsonSerializer.Serialize(new DeviceStatus()))
            .RootElement.GetProperty("uploader").ValueKind.Should().Be(JsonValueKind.Null);
}
