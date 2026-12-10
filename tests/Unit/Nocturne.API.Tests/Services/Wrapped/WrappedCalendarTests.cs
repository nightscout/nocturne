using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Wrapped;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.Wrapped;

public class WrappedCalendarTests
{
    /// <summary>UTC+11 in summer (AEDT), so a local date starts at 13:00 UTC the day before.</summary>
    private static readonly TimeZoneInfo Sydney = Zone("Australia/Sydney");

    private static TimeZoneInfo Zone(string id) =>
        TimeZoneHelper.TryGetTimeZoneInfoFromId(id, out var zone) ? zone : throw new InvalidOperationException(id);

    private static WrappedOpening OpeningAt(string utc, TimeZoneInfo zone) =>
        new WrappedCalendar(new FakeTimeProvider(DateTimeOffset.Parse(utc))).Now(zone);

    [Fact]
    public void TheLastHourOfNovemberIsClosed()
    {
        var opening = OpeningAt("2026-11-30T12:30:00Z", Sydney);

        opening.Open.Should().BeFalse();
        opening.Year.Should().Be(2026);
        opening.OpensOn.Should().Be(new DateOnly(2026, 12, 1));
        opening.ClosesOn.Should().Be(new DateOnly(2027, 1, 31));
    }

    [Fact]
    public void TheFirstOfDecemberOpensTheYearToDate()
    {
        var opening = OpeningAt("2026-11-30T13:30:00Z", Sydney);

        opening.Open.Should().BeTrue();
        opening.Final.Should().BeFalse();
        opening.Year.Should().Be(2026);
        opening.From.Should().Be(new DateOnly(2026, 1, 1));
        opening.To.Should().Be(new DateOnly(2026, 12, 1));
    }

    [Fact]
    public void TheThirtyFirstOfDecemberIsStillTheYearToDate()
    {
        var opening = OpeningAt("2026-12-31T12:30:00Z", Sydney);

        opening.Open.Should().BeTrue();
        opening.Final.Should().BeFalse();
        opening.To.Should().Be(new DateOnly(2026, 12, 31));
    }

    [Fact]
    public void TheFirstOfJanuaryMakesThePreviousYearFinal()
    {
        var opening = OpeningAt("2026-12-31T13:30:00Z", Sydney);

        opening.Open.Should().BeTrue();
        opening.Final.Should().BeTrue();
        opening.Year.Should().Be(2026);
        opening.From.Should().Be(new DateOnly(2026, 1, 1));
        opening.To.Should().Be(new DateOnly(2026, 12, 31));
    }

    [Fact]
    public void TheThirtyFirstOfJanuaryIsTheLastDay()
    {
        var opening = OpeningAt("2027-01-31T12:30:00Z", Sydney);

        opening.Open.Should().BeTrue();
        opening.Final.Should().BeTrue();
        opening.Year.Should().Be(2026);
    }

    [Fact]
    public void TheFirstOfFebruaryCloses()
    {
        var opening = OpeningAt("2027-01-31T13:30:00Z", Sydney);

        opening.Open.Should().BeFalse();
        opening.Year.Should().Be(2027);
        opening.OpensOn.Should().Be(new DateOnly(2027, 12, 1));
    }

    [Fact]
    public void AZoneWestOfUtcReadsTheSameInstantAsTheDayBefore()
    {
        var losAngeles = Zone("America/Los_Angeles");

        OpeningAt("2026-12-01T05:00:00Z", losAngeles).Open.Should().BeFalse();
        OpeningAt("2026-12-01T09:00:00Z", losAngeles).Open.Should().BeTrue();
    }

    [Fact]
    public void AFinalYearReadsFromLocalMidnightToLocalMidnight()
    {
        var opening = WrappedCalendar.On(new DateOnly(2027, 1, 10));

        var (from, to) = opening.Instants(Sydney, new DateTime(2027, 1, 10, 0, 0, 0, DateTimeKind.Utc));

        from.Should().Be(new DateTime(2025, 12, 31, 13, 0, 0, DateTimeKind.Utc));
        to.Should().Be(new DateTime(2026, 12, 31, 13, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void AYearToDateReadsToNow()
    {
        var now = new DateTime(2026, 12, 3, 2, 0, 0, DateTimeKind.Utc);
        var opening = WrappedCalendar.On(new DateOnly(2026, 12, 3));

        var (_, to) = opening.Instants(Sydney, now);

        to.Should().Be(now);
    }
}
