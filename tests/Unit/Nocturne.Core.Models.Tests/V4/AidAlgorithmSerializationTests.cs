using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class AidAlgorithmSerializationTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Rockit_IsReadAndWrittenByName()
    {
        JsonSerializer.Deserialize<AidAlgorithm>("\"Rockit\"", Options).Should().Be(AidAlgorithm.Rockit);
        JsonSerializer.Serialize(AidAlgorithm.Rockit, Options).Should().Be("\"Rockit\"");
    }

    /// <summary>
    /// A client may send the number, and a new value goes last so every earlier one keeps its own.
    /// </summary>
    [Fact]
    public void Rockit_FollowsEveryEarlierValue()
    {
        ((int)AidAlgorithm.Unknown).Should().Be(10);
        ((int)AidAlgorithm.Rockit).Should().Be(11);
    }

    /// <summary>
    /// A name this build does not know fails the whole body, so an uploader cannot send a newer
    /// algorithm to an older server.
    /// </summary>
    [Fact]
    public void AnUnknownName_IsNotRead()
    {
        var read = () => JsonSerializer.Deserialize<AidAlgorithm>("\"NotAnAlgorithm\"", Options);

        read.Should().Throw<JsonException>();
    }
}
