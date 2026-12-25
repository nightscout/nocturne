using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers;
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

    [Theory]
    [InlineData("Site change, left arm", "Site  change,\nleft arm", true)]
    [InlineData("Site change, left arm", "site change, left arm", false)]
    public void NotesAreOneOnlyWhenTheyDifferInNothingButWhitespace(string first, string second, bool expected) =>
        DuplicateMatching.CriteriaMatch(
                RecordType.Note,
                MatchCriteriaMapper.From(new NoteEntity { Text = first }),
                MatchCriteriaMapper.From(new NoteEntity { Text = second }))
            .Should().Be(expected);
}
