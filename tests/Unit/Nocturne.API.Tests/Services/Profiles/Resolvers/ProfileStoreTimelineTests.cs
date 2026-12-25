using FluentAssertions;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

/// <summary>
/// Which store <see cref="ProfileStoreTimeline"/> reads at a time, from the profile document in force then.
/// </summary>
public class ProfileStoreTimelineTests
{
    private const long Hour = 3_600_000;
    private const long T0 = 1_705_320_000_000;

    private static DateTime At(long offset) => DateTimeOffset.FromUnixTimeMilliseconds(T0 + offset).UtcDateTime;

    private static ProfileStoreRow Document(
        string id, long at, string store, bool isDefault = false, string? documentDefault = null) =>
        new(id, true, store, At(at), isDefault, documentDefault);

    private static ProfileStoreRow V4Row(long at, string store, bool isDefault = false) =>
        V4Row(Guid.NewGuid().ToString(), at, store, isDefault);

    private static ProfileStoreRow V4Row(string id, long at, string store, bool isDefault = false) =>
        new(id, false, store, At(at), isDefault);

    [Fact]
    public void ADocumentRecordingADefaultItDoesNotHold_StillReadsItsOwnStoreForTherapy()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("doc", 0, "Alpha", documentDefault: "Missing"),
            Document("doc", 0, "Beta", documentDefault: "Missing"),
        ]);

        timeline.DefaultAt(T0).Should().Be("Alpha");
        timeline.DocumentDefaultIsChosen("doc").Should().BeFalse();
    }

    [Fact]
    public void ANewestDocumentTakingTheTenantsChosenDefault_ReportsItAsChosen()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("doc", 0, "Alpha", documentDefault: "Missing"),
            Document("doc", 0, "Beta", isDefault: true, documentDefault: "Missing"),
        ]);

        timeline.DefaultAt(T0).Should().Be("Beta");
        timeline.DocumentDefaultIsChosen("doc").Should().BeTrue();
    }

    [Fact]
    public void WithNoDocument_DefaultIsReadAndASwitchReadsTheStoreItNames()
    {
        var timeline = ProfileStoreTimeline.From([]);

        timeline.DefaultAt(T0).Should().Be("Default");
        timeline.StoreFor("Weekend", T0).Should().Be("Weekend");
    }

    [Fact]
    public void ANewerDocumentNamingItsOwnStore_LeavesTheEarlierTimeOnTheEarlierDocumentsDefault()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -72 * Hour, "Default"),
            Document("b", -2 * Hour, "Loop Profile", isDefault: true),
        ]);

        timeline.DefaultAt(T0 - 4 * Hour).Should().Be("Default");
        timeline.DefaultAt(T0 - Hour).Should().Be("Loop Profile");
        timeline.ChangesWithin(T0 - 24 * Hour, T0).Should().Equal(T0 - 2 * Hour);
        timeline.ChangesWithin(T0 - 24 * Hour, T0 - 2 * Hour).Should().BeEmpty("a range ends before its end");
        timeline.ChangesWithin(T0 - 2 * Hour, T0).Should().BeEmpty("it starts in the document that starts there");
    }

    [Fact]
    public void TheLaterDefaults_AreThoseOfDocumentsStillToStart_AndOnlyTheNewestFollowsAChoice()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -72 * Hour, "Day", documentDefault: "Day"),
            Document("a", -72 * Hour, "Night", documentDefault: "Day"),
            Document("b", 2 * Hour, "Sport", documentDefault: "Sport"),
            Document("c", 5 * Hour, "Night", isDefault: true, documentDefault: "Night"),
        ]);
        var sport = new ProfileStoreTimeline.LaterDefault("Sport", T0 + 2 * Hour, T0 + 5 * Hour, false);
        var night = new ProfileStoreTimeline.LaterDefault("Night", T0 + 5 * Hour, null, true);

        timeline.DefaultAt(T0).Should().Be("Day");
        timeline.DefaultsAfter(T0).Should().Equal(sport, night);
        timeline.DefaultsAfter(T0 + 2 * Hour).Should().Equal(night);
        timeline.DefaultsAfter(T0 + 5 * Hour).Should().BeEmpty();
        timeline.Names.Should().BeEquivalentTo("Day", "Night", "Sport");
        ProfileStoreTimeline.From([]).DefaultsAfter(T0).Should().BeEmpty();
    }

    [Fact]
    public void ALaterDocumentHoldingTheMark_FollowsAChoiceUnlessItRecordsThatDefaultItself()
    {
        ProfileStoreTimeline Marked(string recorded) => ProfileStoreTimeline.From(
        [
            Document("a", -72 * Hour, "Day", documentDefault: "Day"),
            Document("b", 2 * Hour, "Night", isDefault: true, documentDefault: recorded),
            Document("b", 2 * Hour, "Day", documentDefault: recorded),
            Document("c", 5 * Hour, "Day", documentDefault: "Day"),
        ]);

        Marked("Day").DefaultsAfter(T0).First().Should().Match<ProfileStoreTimeline.LaterDefault>(d => d.Store == "Night" && d.FollowsChoice);
        Marked("Night").DefaultsAfter(T0).First().Should().Match<ProfileStoreTimeline.LaterDefault>(d => d.Store == "Night" && !d.FollowsChoice);
    }

    [Theory]
    [InlineData("Night")]
    [InlineData("Day")]
    public void TheLastUpload_FollowsAChoice_WhenOnlyRowsWrittenThroughV4ComeAfterIt(string marked)
    {
        ProfileStoreTimeline With(string choice, bool onLater) => ProfileStoreTimeline.From(
        [
            Document("a", -72 * Hour, "Day", isDefault: choice == "Day" && !onLater, documentDefault: "Day"),
            Document("a", -72 * Hour, "Night", isDefault: choice == "Night" && !onLater, documentDefault: "Day"),
            Document("b", 2 * Hour, "Day", isDefault: choice == "Day" && onLater, documentDefault: marked),
            Document("b", 2 * Hour, "Night", isDefault: choice == "Night" && onLater, documentDefault: marked),
            new ProfileStoreRow("row", false, "Sport", DateTimeOffset.FromUnixTimeMilliseconds(T0 + 5 * Hour).UtcDateTime, false),
        ]);

        With(marked, onLater: true).DefaultsAfter(T0).Should().OnlyContain(d => d.Store == marked && d.FollowsChoice);
        var other = marked == "Day" ? "Night" : "Day";
        With(other, onLater: false).DefaultsAfter(T0).Should().OnlyContain(d => d.Store == other);
    }

    [Fact]
    public void ALaterRowWrittenThroughV4_BeforeAnUpload_KeepsTheDefaultOfTheDocumentBeforeIt()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -72 * Hour, "Day", isDefault: true, documentDefault: "Day"),
            Document("b", Hour, "Night", documentDefault: "Night"),
            new ProfileStoreRow("row", false, "Sport", DateTimeOffset.FromUnixTimeMilliseconds(T0 + 2 * Hour).UtcDateTime, false),
            Document("c", 5 * Hour, "Day", documentDefault: "Day"),
        ]);

        timeline.DefaultsAfter(T0).Select(d => (d.Store, d.FollowsChoice))
            .Should().Equal(("Night", false), ("Night", false), ("Day", true));
    }

    [Fact]
    public void ALaterRowWrittenThroughV4_FollowsAChoiceToo()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -72 * Hour, "Day", isDefault: true, documentDefault: "Day"),
            Document("a", -72 * Hour, "Night", documentDefault: "Day"),
            new ProfileStoreRow("b", false, "Night", DateTimeOffset.FromUnixTimeMilliseconds(T0 + 2 * Hour).UtcDateTime, false),
            new ProfileStoreRow("c", false, "Sport", DateTimeOffset.FromUnixTimeMilliseconds(T0 + 5 * Hour).UtcDateTime, false),
        ]);

        timeline.DefaultsAfter(T0).Select(d => (d.Store, d.FollowsChoice)).Should().Equal(("Day", true), ("Day", true));
    }

    [Fact]
    public void WithNoDefaultRowLeft_TheNewestDocumentDefaultsToItsStore()
    {
        var timeline = ProfileStoreTimeline.From([Document("a", -72 * Hour, "Loop Profile")]);

        timeline.DefaultAt(T0).Should().Be("Loop Profile");
    }

    [Fact]
    public void AnOlderDocument_DefaultsToTheChosenStore_ElseToTheDefaultOfTheDocumentBeforeIt()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -96 * Hour, "Night"),
            Document("b", -72 * Hour, "Default"),
            Document("b", -72 * Hour, "Night"),
            Document("c", -48 * Hour, "Day"),
            Document("c", -48 * Hour, "Night"),
            Document("d", -24 * Hour, "Day", isDefault: true),
        ]);

        timeline.DefaultAt(T0 - 84 * Hour).Should().Be("Night");
        timeline.DefaultAt(T0 - 60 * Hour).Should().Be("Night");
        timeline.DefaultAt(T0 - 36 * Hour).Should().Be("Day");
        timeline.DefaultAt(T0).Should().Be("Day");
    }

    [Fact]
    public void AStoreWrittenOnItsOwn_IsHeldButDoesNotMoveTheDefault()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -72 * Hour, "Default", isDefault: true),
            V4Row(-24 * Hour, "Exercise"),
        ]);

        timeline.DefaultAt(T0).Should().Be("Default");
        timeline.StoreFor("Exercise", T0).Should().Be("Exercise");
        timeline.StoreFor("Exercise", T0 - 48 * Hour).Should().Be("Default");
    }

    [Fact]
    public void ADefaultPickedFromAnOlderDocument_IsTheNewestDocumentsDefault()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -72 * Hour, "Old", isDefault: true),
            Document("b", -24 * Hour, "Default"),
        ]);

        timeline.DefaultAt(T0).Should().Be("Old");
        timeline.StoreFor("Old", T0).Should().Be("Old");
    }

    [Fact]
    public void AChosenDefaultFromAnOlderDocument_IsHeldByTheNewest()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -72 * Hour, "Old", isDefault: true),
            Document("b", -24 * Hour, "Default"),
        ]);

        timeline.Holds("Old", T0).Should().BeTrue("a switch to it reads its stored schedules, not the ones it was sent with");
    }

    [Fact]
    public void AStoreOfADocumentWrittenAgainOnItsOwn_IsInForceFromThatWrite()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -24 * Hour, "Day"),
            Document("a", -192 * Hour, "Night"),
            Document("b", -96 * Hour, "Loop"),
        ]);

        timeline.StoreFor("Day", T0).Should().Be("Day");
        timeline.StoreFor("Day", T0 - 48 * Hour).Should().Be("Loop");
    }

    [Fact]
    public void ADefaultPickedInTheNewestUpload_HoldsInItsOwnTime_WhenARowIsWrittenAfterIt()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -8 * Hour, "Day", documentDefault: "Day"),
            Document("a", -8 * Hour, "Night", isDefault: true, documentDefault: "Day"),
            V4Row(-4 * Hour, "Exercise"),
        ]);

        timeline.DefaultAt(T0 - 6 * Hour).Should().Be("Night");
    }

    [Fact]
    public void WhileTwoRowsCarryTheDefaultMark_TheNewerIsTheDefault()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            V4Row("day", -Hour, "Day", isDefault: true),
            V4Row("night", -3 * Hour, "Night", isDefault: true),
        ]);

        timeline.DefaultAt(T0).Should().Be("Day");
        timeline.JoinedStoresOf("day").Should().BeEquivalentTo(new Dictionary<string, string> { ["Night"] = "night" });
    }

    [Fact]
    public void TheDefaultRowsDependents_IncludeTheRowsWhoseDefaultPassesThroughAnUploadWithoutOne()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("one", -6 * Hour, "Day", documentDefault: "Day"),
            Document("two", -5 * Hour, "Day"),
            Document("two", -5 * Hour, "Night"),
            V4Row("ex", -4 * Hour, "Ex"),
            Document("three", -3 * Hour, "Night", documentDefault: "Night"),
            Document("four", -2 * Hour, "Night", isDefault: true, documentDefault: "Night"),
        ]);

        timeline.DocumentDefaultOf("ex").Should().Be("Night");
        timeline.DependentsOf("four").Should().Contain("ex");
    }

    [Fact]
    public void ARowsDependents_IncludeTheOneBeforeIt_WhichWasTheNewestUntilItCame()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            V4Row("night", -5 * Hour, "Night"),
            Document("legacy", -4 * Hour, "Day", documentDefault: "Day"),
            V4Row("ex", -3 * Hour, "Ex"),
            V4Row("a", -2 * Hour, "A"),
            V4Row("b", -1 * Hour, "B", isDefault: true),
        ]);

        timeline.DocumentDefaultOf("ex").Should().Be("Day", "it is no longer the newest");
        timeline.DependentsOf("a").Should().Contain("ex");
    }

    [Fact]
    public void ARowsDependents_AreFollowedThroughEveryRowThatKeepsItsDefault()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            V4Row("night1", -5 * Hour, "Night"),
            V4Row("day", -4 * Hour, "Day"),
            V4Row("night2", -3 * Hour, "Night"),
            V4Row("ex", -2 * Hour, "Ex"),
            V4Row("weekend", -1 * Hour, "Weekend", isDefault: true),
        ]);

        timeline.DocumentDefaultOf("ex").Should().Be("Night");
        timeline.DependentsOf("night1").Should().Contain(["day", "night2", "ex"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public void ADocumentAtOrAfterTheEndOfARange_IsNoChangeInIt(int hoursAfterTheEnd)
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -72 * Hour, "Day"),
            Document("b", hoursAfterTheEnd * Hour, "Loop", isDefault: true),
        ]);

        timeline.ChangesWithin(T0 - 24 * Hour, T0).Should().BeEmpty();
    }

    [Fact]
    public void ASwitchToAStoreTheDocumentInForceDoesNotHold_ReadsItsDefault()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -72 * Hour, "Default"),
            Document("b", -24 * Hour, "Renamed", isDefault: true),
        ]);

        timeline.StoreFor("Default", T0 - 48 * Hour).Should().Be("Default");
        timeline.StoreFor("Default", T0).Should().Be("Renamed");
        timeline.Holds("Default", T0).Should().BeFalse();
        timeline.DefaultAt(T0 - 96 * Hour).Should().Be("Renamed", "before the first document the newest is in force");
        timeline.Holds("Default", T0 - 96 * Hour).Should().BeFalse();
    }

    [Fact]
    public void AnOlderDocument_ReadsItsRecordedDefault()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -48 * Hour, "Day", documentDefault: "Night"),
            Document("a", -48 * Hour, "Night", documentDefault: "Night"),
            Document("b", -24 * Hour, "Day", isDefault: true, documentDefault: "Day"),
            Document("b", -24 * Hour, "Night", documentDefault: "Day"),
        ]);

        timeline.DefaultAt(T0 - 36 * Hour).Should().Be("Night");
        timeline.DefaultAt(T0).Should().Be("Day");
    }

    [Fact]
    public void ADefaultPickedSinceTheNewestUpload_IsTheNewestDocumentsDefault()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("a", -24 * Hour, "Day", documentDefault: "Day"),
            Document("a", -24 * Hour, "Night", isDefault: true, documentDefault: "Day"),
        ]);

        timeline.DefaultAt(T0).Should().Be("Night");
    }

    [Fact]
    public void ARowWrittenOnItsOwn_JoinsEachOtherStoreFromTheNewestDocumentHoldingItAtOrBeforeIt()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("doc", -96 * Hour, "Day"),
            Document("doc", -96 * Hour, "Night", isDefault: true),
            V4Row("night1", -72 * Hour, "Night"),
            V4Row("day1", -48 * Hour, "Day"),
            V4Row("night2", -24 * Hour, "Night"),
        ]);

        timeline.JoinedStoresOf("day1").Should().BeEquivalentTo(new Dictionary<string, string> { ["Night"] = "night1" });
        timeline.JoinedStoresOf("night2").Should().BeEquivalentTo(new Dictionary<string, string> { ["Day"] = "day1" });
        timeline.JoinedStoresOf("doc").Should().BeEmpty("a document carries all of its stores");
        timeline.JoinedStoresOf("missing").Should().BeEmpty();
    }

    [Fact]
    public void ADocumentsDependents_AreTheRowsJoiningIt_TheRowsUpToTheNextDocument_TheRowBeforeTheNewest_AndThoseReadingItsDefault()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("first", -96 * Hour, "Day"),
            Document("first", -96 * Hour, "Night", isDefault: true),
            V4Row("exercise", -72 * Hour, "Exercise"),
            V4Row("day", -60 * Hour, "Day"),
            Document("second", -48 * Hour, "Night"),
            V4Row("sick", -24 * Hour, "Sick"),
            V4Row("newest", -12 * Hour, "Day"),
        ]);

        timeline.DependentsOf("first").Should().BeEquivalentTo(
            ["exercise", "day", "sick", "newest"], "it holds the default row the newest and the next document read");
        timeline.DependentsOf("exercise").Should().BeEquivalentTo("day");
        timeline.DependentsOf("day").Should().BeEmpty(
            "the next document replaces the store set, and it and the rows after it read the chosen default");
        timeline.DependentsOf("second").Should().BeEquivalentTo("exercise", "day", "sick", "newest");
        timeline.DependentsOf("newest").Should().BeEquivalentTo("sick");
        timeline.HasRowsWrittenThroughV4.Should().BeTrue();
        ProfileStoreTimeline.From([Document("a", -1, "Day")]).HasRowsWrittenThroughV4.Should().BeFalse();
    }

    [Fact]
    public void TheDefaultRowsDocument_HasEveryDocumentWhoseDefaultIsReadOffIt_AsADependent()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            V4Row("night1", -5 * Hour, "Night"),
            V4Row("day1", -4 * Hour, "Day", isDefault: true),
            V4Row("day2", -3 * Hour, "Day"),
            V4Row("night2", -2 * Hour, "Night"),
            V4Row("ex", -1 * Hour, "Ex"),
        ]);

        timeline.DependentsOf("day1").Should().BeEquivalentTo("night1", "day2", "night2", "ex");
        timeline.JoinersOf("day1").Should().BeEmpty("a newer row holds its store before any row joins it");
        timeline.JoinersOf("day2").Should().BeEquivalentTo("night2", "ex");
    }

    [Fact]
    public void RowsAfterTheNewestUpload_KeepTheChosenDefault_AndAreDependentsOfTheNextUpload_WhichEndsThat()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            V4Row("night", -5 * Hour, "Night", isDefault: true),
            Document("legacy", -4 * Hour, "Day", documentDefault: "Day"),
            V4Row("ex", -3 * Hour, "Ex"),
            V4Row("a", -2 * Hour, "A"),
            V4Row("b", -1 * Hour, "B"),
        ]);

        foreach (var id in new[] { "legacy", "ex", "a", "b" })
            timeline.DocumentDefaultOf(id).Should().Be("Night", "a row that only adds its store does not change the time before it");

        var uploaded = ProfileStoreTimeline.From(
        [
            V4Row("night", -5 * Hour, "Night", isDefault: true),
            Document("legacy", -4 * Hour, "Day", documentDefault: "Day"),
            V4Row("ex", -3 * Hour, "Ex"),
            V4Row("a", -2 * Hour, "A"),
            Document("next", -1 * Hour, "Day", documentDefault: "Day"),
        ]);
        uploaded.DocumentDefaultOf("ex").Should().Be("Day");
        uploaded.DependentsOf("next").Should().Contain(["a", "ex"]);

        // The upload takes the default mark, so the rows it changed read the chosen default, whatever follows it.
        ProfileStoreRow[] marked =
        [
            V4Row("night", -5 * Hour, "Night"),
            Document("legacy", -4 * Hour, "Day", documentDefault: "Day"),
            V4Row("ex", -3 * Hour, "Ex"),
            V4Row("a", -2 * Hour, "A"),
            Document("next", -1 * Hour, "Day", isDefault: true, documentDefault: "Day"),
        ];
        foreach (var later in new ProfileStoreRow[][] { [], [V4Row("b", 0, "B")], [Document("last", 0, "Day", documentDefault: "Day")] })
            ProfileStoreTimeline.From([.. marked, .. later]).DependentsOf("next").Should().Contain(["a", "ex"]);
    }

    [Fact]
    public void AnEditOfTheChosenProfile_AfterAnUploadThatRecordsAnother_KeepsTheDefaultOfTheTimeSinceThatUpload()
    {
        ProfileStoreRow[] before =
        [
            V4Row("mine1", -5 * Hour, "Mine", isDefault: true),
            Document("upload", -4 * Hour, "Loop", documentDefault: "Loop"),
        ];

        var edited = ProfileStoreTimeline.From([.. before, V4Row("mine2", -1 * Hour, "Mine")]);

        foreach (var hours in new[] { -5, -4, -2, 0 })
            edited.DefaultAt(T0 + hours * Hour).Should().Be(ProfileStoreTimeline.From(before).DefaultAt(T0 + hours * Hour)).And.Be("Mine");
    }

    [Fact]
    public void ACopyThatBecomesTheDefault_LeavesTheTimeOfTheUploadBeforeIt()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("upload", -4 * Hour, "Loop", documentDefault: "Loop"),
            V4Row("copy", -1 * Hour, "Mine", isDefault: true),
        ]);

        timeline.DefaultAt(T0 - 2 * Hour).Should().Be("Loop");
        timeline.DefaultAt(T0).Should().Be("Mine");
    }

    [Fact]
    public void ARowReadingTheDefaultRowsStore_IsNotADependentOfTheRowAfterIt()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            V4Row("night", -5 * Hour, "Night", isDefault: true),
            Document("legacy", -4 * Hour, "Day", documentDefault: "Night"),
            Document("legacy", -4 * Hour, "Night", documentDefault: "Night"),
            V4Row("ex", -3 * Hour, "Ex"),
            V4Row("a", -2 * Hour, "A"),
            V4Row("b", -1 * Hour, "B"),
        ]);

        timeline.DocumentDefaultOf("ex").Should().Be("Night");
        timeline.DependentsOf("a").Should().NotContain("ex", "it reads the same default and stores as the newest");
    }

    [Fact]
    public void WithoutALegacyDocument_ARowReadingAnotherDefaultThanTheDefaultRow_IsNotADependentOfTheRowAfterIt()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            V4Row("night", -3 * Hour, "Night"),
            V4Row("day", -2 * Hour, "Day"),
            V4Row("ex", -1 * Hour, "Ex", isDefault: true),
        ]);

        timeline.DocumentDefaultOf("day").Should().Be("Night");
        timeline.DependentsOf("ex").Should().BeEquivalentTo(
            ["night", "day"], "the default row's write is what changes the default of the rows before it");
        timeline.DependentsOf("day").Should().NotContain("night");
    }

    [Fact]
    public void WithoutALegacyDocument_ALaterRowReadingAnotherDefaultThanTheDefaultRow_IsNotADependentOfTheRowAfterIt()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            V4Row("night", -5 * Hour, "Night"),
            V4Row("day", -4 * Hour, "Day"),
            V4Row("ex", -3 * Hour, "Ex"),
            V4Row("flag", -2 * Hour, "Weekend", isDefault: true),
            V4Row("b", -1 * Hour, "B"),
        ]);

        timeline.DocumentDefaultOf("day").Should().Be("Night");
        timeline.DependentsOf("ex").Should().NotContain(
            "day", "as the newest it read the default row's store only before that row was written, whose write re-sends it");
    }

    [Fact]
    public void WithoutADefaultRow_ARowAfterALegacyDocument_IsNotADependentOfTheRowAfterIt()
    {
        var timeline = ProfileStoreTimeline.From(
        [
            Document("legacy", -4 * Hour, "Day", documentDefault: "Day"),
            V4Row("ex", -3 * Hour, "Ex"),
            V4Row("a", -2 * Hour, "A"),
            V4Row("b", -1 * Hour, "B"),
        ]);

        timeline.DocumentDefaultOf("ex").Should().Be("Day");
        timeline.DependentsOf("a").Should().NotContain(
            "ex", "with no default row the newest reads the default before it, as the older rows do");
    }
}
