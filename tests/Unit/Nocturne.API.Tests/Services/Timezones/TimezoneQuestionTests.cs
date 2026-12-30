using FluentAssertions;
using Nocturne.API.Models;
using Nocturne.Core.Models.Timezones;
using Xunit;

namespace Nocturne.API.Tests.Services.Timezones;

[Trait("Category", "Unit")]
public class TimezoneQuestionTests
{
    private const string Sydney = "Australia/Sydney";
    private const string Brisbane = "Australia/Brisbane";
    private static readonly DateTimeOffset Now = new(2026, 7, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid OriginId = Guid.CreateVersion7();

    private static TimezoneTimelineEntry Origin(string zone, string? alternative = null) =>
        new() { Id = OriginId, EffectiveFrom = DateTime.MinValue, Timezone = zone, AlternativeTimezone = alternative };

    private static TimezoneTimelineEntry Trip(string zone) =>
        new() { Id = Guid.CreateVersion7(), EffectiveFrom = new DateTime(2026, 3, 1), Timezone = zone };

    private static TimezoneQuestion? Ask(string? setup, params TimezoneTimelineEntry[] entries) =>
        TimezoneQuestion.Of(entries, setup, Now);

    [Theory]
    [InlineData(null)]
    [InlineData("UTC")]
    [InlineData("Etc/GMT-10")]
    public void AGuess_AsksForOneOfItsTwoZones(string? setup)
    {
        var question = Ask(setup, Origin(Sydney, Brisbane));

        question.Should().BeEquivalentTo(new TimezoneQuestion(OriginId, true, [Sydney, Brisbane]), o => o.WithStrictOrdering());
    }

    [Fact]
    public void AGuess_IsAskedAboutAlsoAfterATrip() =>
        Ask(null, Origin(Sydney, Brisbane), Trip("Asia/Tokyo"))!.IsGuess.Should().BeTrue();

    [Theory]
    [InlineData(Sydney)]
    [InlineData("Australia/Melbourne")]
    public void SettingsWithTheClockOfTheStoredZone_LeaveNothingToAsk(string setup)
    {
        Ask(setup, Origin(Sydney, Brisbane)).Should().BeNull();
        Ask(setup, Origin(Sydney)).Should().BeNull();
    }

    [Theory]
    [InlineData(Brisbane, new[] { Sydney, Brisbane })]
    [InlineData("Australia/Perth", new[] { Sydney, "Australia/Perth", Brisbane })]
    public void AGuess_AlsoOffersTheZoneOfTheSettings_Once(string setup, string[] choices) =>
        Ask(setup, Origin(Sydney, Brisbane))!.Choices.Should().Equal(choices);

    /// <summary>In winter the two zones read the same, and still differ.</summary>
    [Fact]
    public void AStoredZoneThatIsNotTheOneOfTheSettings_IsAskedAbout() =>
        Ask(Brisbane, Origin(Sydney)).Should().BeEquivalentTo(
            new TimezoneQuestion(OriginId, false, [Sydney, Brisbane]), o => o.WithStrictOrdering());

    /// <summary>A trip keeps a wrong first entry wrong; a move to the zone of the settings explains the difference.</summary>
    [Fact]
    public void AHistoryWithLaterEntries_IsAskedAboutUnlessOneHasTheZoneOfTheSettings()
    {
        Ask(Brisbane, Origin(Sydney), Trip("Asia/Tokyo"), Trip(Sydney))!.EntryId.Should().Be(OriginId);
        Ask("America/New_York", Origin("Europe/Berlin"), Trip("America/New_York")).Should().BeNull();
        Ask("America/New_York", Origin("Europe/Berlin"), Trip("America/Toronto")).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Brisbane)]
    [InlineData("Australia/Perth")]
    public void AnEntryThatAPersonSaved_IsNotAskedAbout(string? setup)
    {
        var origin = Origin(Sydney);
        origin.ConfirmedAt = Now.UtcDateTime;

        Ask(setup, origin).Should().BeNull();
    }

    [Fact]
    public void NothingIsAsked_WithoutAFirstEntryOrSettings()
    {
        Ask(Brisbane, Trip(Sydney)).Should().BeNull();
        Ask(Brisbane).Should().BeNull();
        Ask(null, Origin(Sydney)).Should().BeNull();
    }
}
