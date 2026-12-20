using FluentAssertions;
using Nocturne.Infrastructure.Data.Extensions;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>A part added to a stored record ends with the source its stored siblings end with after an upsert.</summary>
[Trait("Category", "Unit")]
public class StoredDataSourceExtensionsTests
{
    [Theory]
    [InlineData("aaps", "loop", "aaps")]
    [InlineData("aaps", null, "aaps")]
    [InlineData(null, "loop", "loop")]
    [InlineData("", "loop", "loop")]
    [InlineData("nightscout-api-import", "loop", "loop")]
    [InlineData("mongodb-import", "loop", "loop")]
    [InlineData("nightscout-api-import", null, "nightscout-api-import")]
    [InlineData("aaps", "aaps", "aaps")]
    public void TheAddedPart_EndsWithTheSourceItsOneSiblingEndsWith(string? stored, string? uploaded, string? expected) =>
        StoredDataSourceExtensions.SourceOfAddedPart([stored], uploaded).Should().Be(expected);

    [Fact]
    public void TheFirstSiblingThatNamesASource_IsTheRecordsOne() =>
        StoredDataSourceExtensions.SourceOfAddedPart([null, "", "aaps", "xdrip"], "loop").Should().Be("aaps");

    [Fact]
    public void NoSiblings_TakeTheUpload() =>
        StoredDataSourceExtensions.SourceOfAddedPart([], "loop").Should().Be("loop");
}
