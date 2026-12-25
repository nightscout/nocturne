using FluentAssertions;
using Nocturne.Infrastructure.Data.Extensions;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>A part added to a stored record takes the sync key its stored siblings end with after an upsert, or keeps the upload's.</summary>
[Trait("Category", "Unit")]
public class StoredDataSourceExtensionsTests
{
    [Fact]
    public void ASiblingTheUploadCannotClaim_GivesItsWholeKey() =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([("aaps", "stored-id")], "loop").Should().Be(("aaps", "stored-id"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nightscout-api-import")]
    [InlineData("mongodb-import")]
    public void ASiblingTheUploadClaims_LeavesThePartWithTheUploadsKey(string? stored) =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([(stored, "stored-id")], "loop").Should().BeNull();

    [Theory]
    [InlineData("nightscout-api-import")]
    [InlineData("aaps")]
    public void AnUploadThatNamesNoSource_ClaimsNothing(string stored) =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([(stored, "stored-id")], null).Should().Be((stored, "stored-id"));

    [Fact]
    public void TheSameUploader_KeepsTheStoredKey() =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([("aaps", "stored-id")], "aaps").Should().Be(("aaps", "stored-id"));

    [Fact]
    public void TheFirstSiblingThatNamesASource_IsTheRecordsOne() =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([(null, "a"), ("", "b"), ("aaps", "c"), ("xdrip", "d")], "loop")
            .Should().Be(("aaps", "c"));

    [Fact]
    public void NoSiblings_LeaveThePartWithTheUploadsKey() =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([], "loop").Should().BeNull();

    [Theory]
    [InlineData("nightscout-api-import")]
    [InlineData("mongodb-import")]
    [InlineData("aaps")]
    public void AnEditNeverClaimsASiblingThatNamesASource(string stored) =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([(stored, "stored-id")], "loop", edit: true).Should().Be((stored, "stored-id"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AnEditNeverClaimsASiblingThatNamesNone_SoThePartTakesNoSource(string? stored) =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([(stored, "stored-id")], "loop", edit: true).Should().Be(((string?)null, (string?)null));

    [Fact]
    public void AnEditWithNoSiblings_LeavesThePartWithTheUploadsKey() =>
        StoredDataSourceExtensions.SyncKeyOfAddedPart([], "loop", edit: true).Should().BeNull();
}
