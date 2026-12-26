using FluentAssertions;
using Nocturne.API.Services.Health;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Health;
using Xunit;

namespace Nocturne.API.Tests.Services.Health;

[Trait("Category", "Unit")]
public class HealthSourceOrderTests
{
    private static readonly DateTime First = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime[] Days = [.. Enumerable.Range(0, 5).Select(d => First.AddDays(d))];

    [Fact]
    public void WithoutAChoice_ADirectSourceComesBeforeARelay_AndDemoDataLast()
    {
        string?[] sources =
        [
            DataSources.DemoService, null, DataSources.NightscoutConnector, DataSources.GlookoConnector, "watch-b", "watch-a",
            DataSources.XDrip, DataSources.OuraConnector, DataSources.GoogleHealthConnector,
        ];

        sources.Order(new HealthSourceOrder(null)).Should().Equal(
            DataSources.GoogleHealthConnector, DataSources.OuraConnector, DataSources.XDrip, "watch-a", "watch-b",
            DataSources.GlookoConnector, DataSources.NightscoutConnector, null, DataSources.DemoService);
    }

    [Fact]
    public void ACopiedSource_HasThePlaceOfTheSourceItIsThere_AfterThatSourceItself()
    {
        static string Copied(string origin) => $"{DataSources.NocturneRemoteConnector}/{origin}";
        string?[] sources =
        [
            DataSources.NocturneRemoteConnector, Copied(DataSources.DemoService), Copied(DataSources.GlookoConnector), "watch",
            Copied(Copied(DataSources.GoogleHealthConnector)),
            Copied("watch"), DataSources.OuraConnector, Copied(DataSources.GoogleHealthConnector), DataSources.GoogleHealthConnector,
        ];

        sources.Order(new HealthSourceOrder(null)).Should().Equal(
            DataSources.GoogleHealthConnector, Copied(DataSources.GoogleHealthConnector),
            Copied(Copied(DataSources.GoogleHealthConnector)), DataSources.OuraConnector, "watch", Copied("watch"),
            Copied(DataSources.GlookoConnector), DataSources.NocturneRemoteConnector, Copied(DataSources.DemoService));
        sources.Order(new HealthSourceOrder(Copied(DataSources.GlookoConnector))).First().Should().Be(Copied(DataSources.GlookoConnector));
        sources.Order(new HealthSourceOrder(DataSources.GoogleHealthConnector)).Take(2)
            .Should().Equal([DataSources.GoogleHealthConnector, Copied(DataSources.GoogleHealthConnector)], "a choice names the source and not its copy");
    }

    [Theory]
    [InlineData("glooko-connector", "glooko-connector")]
    [InlineData("GLOOKO-connector", "glooko-connector")]
    [InlineData("gone", "google-health-connector")]
    [InlineData("", "google-health-connector")]
    public void TheChoiceComesFirst_AndAChoiceWithNoRecordsChangesNothing(string chosen, string first) =>
        new[] { DataSources.GoogleHealthConnector, null, DataSources.GlookoConnector }
            .Min(new HealthSourceOrder(chosen)).Should().Be(first);

    [Fact]
    public void ASourceIsHiddenOnTheDaysOfAnother_AndNeighbouringDaysAreOneSpan()
    {
        var hidden = HiddenSourceSpans.Of(Days,
        [
            new("a", 0, true), new("a", 1, true), new("a", 3, true),
            new("b", 0, true), new("b", 1, true), new("b", 2, true), new("b", 3, true),
        ], new HealthSourceOrder("a"));

        var b = hidden.Sources.Should().ContainSingle().Subject;
        b.DataSource.Should().Be("b");
        b.Starts.Should().Equal(Days[0], Days[3]);
        b.Ends.Should().Equal(Days[2], Days[4]);
    }

    [Fact]
    public void ADayThatNoSourceCanOwnHidesNothing_AndOneWhoCannotOwnIsHiddenByOneWhoCan()
    {
        var hidden = HiddenSourceSpans.Of(Days,
            [new("a", 0, false), new(null, 0, false), new("a", 1, false), new(null, 1, true)], new HealthSourceOrder("a"));

        var a = hidden.Sources.Should().ContainSingle().Subject;
        a.DataSource.Should().Be("a");
        a.Starts.Should().Equal(Days[1]);
    }

    [Fact]
    public void RecordsWithNoSourceNameOwnADayBeforeDemoData()
    {
        var hidden = HiddenSourceSpans.Of(Days, [new(DataSources.DemoService, 0, true), new(null, 0, true)], new HealthSourceOrder(null));

        hidden.Sources.Should().ContainSingle().Which.DataSource.Should().Be(DataSources.DemoService);
    }

    [Fact]
    public void OnlyTheDaysThatTwoSourcesCanShareAreAsked()
    {
        HealthSourceExtent[] extents =
        [
            new("a", First.AddYears(-50), First.AddDays(3).AddHours(1)),
            new("b", First.AddDays(1).AddHours(20), First.AddYears(50)),
        ];

        HealthSourceRule.SharedDays(extents, null, null, TimeZoneInfo.Utc).Should().Equal(Days[1], Days[2], Days[3], Days[4]);
        HealthSourceRule.SharedDays(extents, Days[2].AddHours(5), Days[2].AddHours(6), TimeZoneInfo.Utc).Should().Equal(Days[2], Days[3]);
        HealthSourceRule.SharedDays(extents, First.AddDays(9), null, TimeZoneInfo.Utc).Should().BeEmpty();
    }

    [Fact]
    public void OneDayInWhichASourceEndsBeforeTheOtherStartsIsShared() =>
        HealthSourceRule.SharedDays(
                [new("a", First, First.AddHours(8)), new("b", First.AddHours(20), First.AddHours(21))], null, null, TimeZoneInfo.Utc)
            .Should().Equal(Days[0], Days[1]);
}
