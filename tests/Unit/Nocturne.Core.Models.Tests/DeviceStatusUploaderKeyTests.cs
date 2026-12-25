using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class DeviceStatusUploaderKeyTests
{
    private static DeviceStatus Read(string json) => JsonSerializer.Deserialize<DeviceStatus>(json)!;

    [Theory]
    [InlineData("""{"device":"d"}""", null, null)]
    [InlineData("""{"device":"d","uploaderBattery":65}""", null, "65")]
    [InlineData("""{"device":"d","uploader":{"battery":65}}""", 65, null)]
    [InlineData("""{"device":"d","uploader":{"battery":1},"uploaderBattery":65}""", 1, "65")]
    [InlineData("""{"device":"d","uploaderBattery":65,"uploader":{"battery":1}}""", 1, "65")]
    public void AStatus_IsWrittenWithTheBatteryKeysItWasSentWith(string json, int? nested, string? flattened)
    {
        var written = JsonSerializer.SerializeToNode(Read(json))!.AsObject();

        written.ContainsKey("uploader").Should().Be(nested is not null);
        written["uploader"]?["battery"]!.GetValue<int>().Should().Be(nested);
        written["uploaderBattery"]?.ToJsonString().Should().Be(flattened);
        written.ContainsKey("uploaderBattery").Should().Be(flattened is not null);
    }

    [Fact]
    public void ANullUploader_IsWrittenAsNull()
    {
        var written = JsonSerializer.SerializeToNode(Read("""{"uploader":null}"""))!.AsObject();

        written.ContainsKey("uploader").Should().BeTrue();
        written["uploader"].Should().BeNull();
    }

    [Theory]
    [InlineData("""{"uploaderBattery":65}""", 65)]
    [InlineData("""{"uploader":{"battery":42}}""", 42)]
    [InlineData("""{"uploader":{"battery":1},"uploaderBattery":65}""", 65)]
    [InlineData("""{"uploader":null,"uploaderBattery":65}""", 65)]
    [InlineData("""{"uploader":null}""", null)]
    [InlineData("{}", null)]
    public void ReportedUploaderBattery_IsTheFlattenedOneWhenThereIsOne(string json, int? expected) =>
        Read(json).ReportedUploaderBattery.Should().Be(expected);

    [Theory]
    [InlineData("""{"uploaderBattery":65}""", """{"battery":65}""")]
    [InlineData("""{"uploader":{"battery":1,"name":"phone"},"uploaderBattery":65}""", """{"battery":65}""")]
    [InlineData("""{"uploader":null,"uploaderBattery":65}""", """{"battery":65}""")]
    [InlineData("""{"uploader":{"battery":42,"name":"phone"}}""", """{"battery":42,"name":"phone"}""")]
    [InlineData("{}", null)]
    public void LoadUploaderBattery_PutsTheFlattenedOneInPlaceOfTheUploader(string json, string? uploader)
    {
        var status = Read(json);

        status.LoadUploaderBattery();

        status.UploaderBattery.Should().BeNull();
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        JsonNode.DeepEquals(JsonSerializer.SerializeToNode(status.Uploader, options), uploader is null ? null : JsonNode.Parse(uploader))
            .Should().BeTrue();
    }

    [Fact]
    public void UploaderSnapshot_AssumesAnUploaderKey() =>
        new UploaderSnapshot().HasUploaderBlock.Should().BeTrue();
}
