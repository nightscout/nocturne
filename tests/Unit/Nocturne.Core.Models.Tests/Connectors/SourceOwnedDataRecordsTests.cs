using FluentAssertions;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Core.Models.Tests.Connectors;

[Trait("Category", "Unit")]
public class SourceOwnedDataRecordsTests
{
    [Fact]
    public void AStreamKeyKeepsTheDataSourceApartFromTheDevice() =>
        StreamKey.Of("glooko-connector", null).Should().NotBe(StreamKey.Of(null, "glooko-connector"));

    [Fact]
    public void AStreamKeyNamesBothHandles() =>
        StreamKey.Of("a", "b").Should().Be($"{StreamKey.Present}a{StreamKey.Separator}{StreamKey.Present}b");

    [Fact]
    public void AStreamKeyTellsANullHandleFromAnEmptyOne()
    {
        StreamKey.Of(null, "x").Should().NotBe(StreamKey.Of("", "x"));
        StreamKey.Of("x", null).Should().NotBe(StreamKey.Of("x", ""));
    }
}
