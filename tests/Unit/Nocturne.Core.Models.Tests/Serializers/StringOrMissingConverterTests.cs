using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.Serializers;
using Xunit;

namespace Nocturne.Core.Models.Tests.Serializers;

[Trait("Category", "Unit")]
public class StringOrMissingConverterTests
{
    private sealed class Holder
    {
        [System.Text.Json.Serialization.JsonConverter(typeof(StringOrMissingConverter))]
        public string? Key { get; set; }

        public int After { get; set; }
    }

    private static Holder Read(string value) =>
        JsonSerializer.Deserialize<Holder>($$"""{"Key":{{value}},"After":7}""")!;

    [Fact]
    public void AStringValue_IsRead()
    {
        Read("\"cal\"").Key.Should().Be("cal");
    }

    [Theory]
    [InlineData("5")]
    [InlineData("5.5")]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("""{"code":2}""")]
    [InlineData("""["cal"]""")]
    [InlineData("null")]
    public void AValueThatIsNotAString_ReadsAsNull_AndLeavesTheRestOfTheDocument(string value)
    {
        var holder = Read(value);

        holder.Key.Should().BeNull(value);
        holder.After.Should().Be(7);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("""{"code":2}""")]
    [InlineData("""["cal"]""")]
    public async Task AValueThatIsNotAString_ReadsAsNull_WhenTheBodyArrivesAFewBytesAtATime(string value)
    {
        await using var stream = new OneByteAtATimeStream(Encoding.UTF8.GetBytes($$"""{"Key":{{value}},"After":7}"""));

        var holder = await JsonSerializer.DeserializeAsync<Holder>(stream);

        holder!.Key.Should().BeNull(value);
        holder.After.Should().Be(7);
    }

    [Fact]
    public void AStringValue_IsWrittenAsAString()
    {
        JsonSerializer.Serialize(new Holder { Key = "cal" }).Should().Contain("\"Key\":\"cal\"");
    }
}
