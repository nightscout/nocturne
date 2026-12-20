using FluentAssertions;
using Nocturne.Infrastructure.Data.Extensions;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>A part added to a stored record ends with the sync key its stored siblings end with after an upsert.</summary>
[Trait("Category", "Unit")]
public class StoredDataSourceExtensionsTests
{
    private static readonly SyncKey Upload = new("loop", "loop-id");

    [Theory]
    [InlineData("aaps", "aaps")]
    [InlineData(null, "loop")]
    [InlineData("", "loop")]
    [InlineData("nightscout-api-import", "loop")]
    [InlineData("mongodb-import", "loop")]
    public void TheAddedPart_EndsWithTheKeyItsOneSiblingEndsWith(string? stored, string expected)
    {
        var key = StoredDataSourceExtensions.SyncKeyOfAddedPart([new(stored, "stored-id")], Upload);

        key.DataSource.Should().Be(expected);
        key.SyncIdentifier.Should().Be(expected == "loop" ? "loop-id" : "stored-id");
    }

    [Theory]
    [InlineData("nightscout-api-import")]
    [InlineData("aaps")]
    public void AnUploadThatNamesNoSource_ClaimsNothing(string stored) =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([new(stored, "stored-id")], new SyncKey(null, "loop-id"))
            .Should().Be(new SyncKey(stored, "stored-id"));

    [Fact]
    public void TheSameUploader_KeepsTheStoredKey() =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([new("aaps", "stored-id")], new SyncKey("aaps", "aaps-id"))
            .Should().Be(new SyncKey("aaps", "stored-id"));

    [Fact]
    public void TheFirstSiblingThatNamesASource_IsTheRecordsOne() =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([new(null, "a"), new("", "b"), new("aaps", "c"), new("xdrip", "d")], Upload)
            .Should().Be(new SyncKey("aaps", "c"));

    [Fact]
    public void NoSiblings_TakeTheUpload() =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([], Upload).Should().Be(Upload);
}
