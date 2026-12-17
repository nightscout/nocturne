using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Services;

[Trait("Category", "Unit")]
public class DuplicateMatchingTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("unknown", false)]
    [InlineData("Unknown", false)]
    [InlineData(DataSources.MongoDbImport, false)]
    [InlineData(DataSources.NightscoutApiImport, false)]
    [InlineData(DataSources.NightscoutConnector, true)]
    [InlineData("xdrip", true)]
    public void OnlyASourceThatNamesOneUploaderEstablishesCrossSourceProvenance(string? source, bool expected) =>
        DuplicateMatching.CanEstablishCrossSource(source).Should().Be(expected);
}
