using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Nocturne.Core.Models.Serializers;
using Xunit;

namespace Nocturne.Core.Models.Tests.Serializers;

/// <summary>
/// A request body is read in partial buffers, where a converter that skips a value with Skip throws
/// and fails the whole document. Each converter here must read what it skips, and the key after it.
/// </summary>
[Trait("Category", "Unit")]
public class ConverterPartialBufferTests
{
    private sealed class Text
    {
        [JsonConverter(typeof(FlexibleStringConverter))]
        public string? Key { get; set; }

        public int After { get; set; }
    }

    private sealed class Direction
    {
        [JsonConverter(typeof(FlexibleDirectionConverter))]
        public string? Key { get; set; }

        public int After { get; set; }
    }

    private sealed class Uploader
    {
        [JsonConverter(typeof(UploaderStatusConverter))]
        public UploaderStatus? Key { get; set; }

        public int After { get; set; }
    }

    private sealed class Target
    {
        [JsonConverter(typeof(LoopTargetRangeConverter))]
        public LoopTargetRange? Key { get; set; }

        public int After { get; set; }
    }

    private static async Task<T> ReadAsync<T>(string value)
    {
        await using var stream = new OneByteAtATimeStream(Encoding.UTF8.GetBytes($$"""{"Key":{{value}},"After":7}"""));
        return (await JsonSerializer.DeserializeAsync<T>(stream))!;
    }

    [Theory]
    [InlineData("""{"code":2}""")]
    [InlineData("""["warmup"]""")]
    public async Task FlexibleStringConverter_ReadsAContainerAsNull(string value)
    {
        var read = await ReadAsync<Text>(value);

        read.Key.Should().BeNull();
        read.After.Should().Be(7);
    }

    [Theory]
    [InlineData("""{"code":2}""")]
    [InlineData("""["Flat"]""")]
    [InlineData("true")]
    public async Task FlexibleDirectionConverter_ReadsWhatItCannotUseAsNull(string value)
    {
        var read = await ReadAsync<Direction>(value);

        read.Key.Should().BeNull();
        read.After.Should().Be(7);
    }

    [Fact]
    public async Task UploaderStatusConverter_ReadsAnArrayAsANullThatWasSent()
    {
        var read = await ReadAsync<Uploader>("""["a",{"b":1}]""");

        read.Key.Should().BeEquivalentTo(new UploaderStatus { SentAsNull = true });
        read.After.Should().Be(7);
    }

    [Fact]
    public async Task UploaderStatusConverter_ReadsAnObject()
    {
        var read = await ReadAsync<Uploader>("""{"name":"xDrip","battery":80}""");

        read.Key!.Name.Should().Be("xDrip");
        read.After.Should().Be(7);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("5")]
    [InlineData("\"text\"")]
    public async Task LoopTargetRangeConverter_ReadsAScalarAsNull(string value)
    {
        var read = await ReadAsync<Target>(value);

        read.Key.Should().BeNull();
        read.After.Should().Be(7);
    }

    [Fact]
    public async Task LoopTargetRangeConverter_SkipsAnUnknownPropertyOfAnyShape()
    {
        var read = await ReadAsync<Target>("""{"minValue":100,"extra":{"a":[1,2]},"maxValue":120,"more":[[1]]}""");

        read.Key.Should().BeEquivalentTo(new LoopTargetRange { MinValue = 100, MaxValue = 120 });
        read.After.Should().Be(7);
    }

    [Fact]
    public async Task LoopTargetRangeConverter_SkipsANestedContainerInAnArray()
    {
        var read = await ReadAsync<Target>("""[100,[1,2],120]""");

        read.Key.Should().BeNull();
        read.After.Should().Be(7);
    }
}
