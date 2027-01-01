using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Setup;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

public class ArrivalsTests
{
    private static readonly DateTimeOffset Start = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Alex = Guid.NewGuid();
    private static readonly Guid Sam = Guid.NewGuid();

    private readonly Arrivals _arrivals = new();

    private static ShownPerson With(Guid person, double? seconds) => new(person, new GlucosePanel(
        null, GlucoseField.InRange, "121", "mg/dL", null, "In range", null, null,
        seconds is { } s ? new GlucoseHistory([new GlucosePoint(Start.AddHours(-1), 100), new GlucosePoint(Start.AddSeconds(s), 121)], null, false) : null));

    [Theory]
    [InlineData(0, false)]
    [InlineData(15, false)]
    [InlineData(-15, false)]
    [InlineData(60, true)]
    [InlineData(300, true)]
    [InlineData(-300, false)]
    [InlineData(1500, false)]
    public void Only_a_glucose_that_was_measured_after_the_last_one_is_new(int seconds, bool isNew)
    {
        _arrivals.Of([With(Alex, 0)]).Should().BeEmpty("nothing was there before it");

        _arrivals.Of([With(Alex, seconds)]).Should().HaveCount(isNew ? 1 : 0);

        _arrivals.Of([With(Alex, seconds)]).Should().BeEmpty("it is there now");
    }

    [Fact]
    public void It_says_whose_glucose_is_new()
    {
        _arrivals.Of([With(Alex, 0), With(Sam, 0)]);

        _arrivals.Of([With(Alex, 0), With(Sam, 300)]).Should().Equal(1);
        _arrivals.Of([With(Alex, 300), With(Sam, null)]).Should().Equal(0);
        _arrivals.Of([With(Alex, 300), With(Sam, 600)]).Should().BeEmpty("there was none to move from");
    }

    [Fact]
    public void Nothing_is_new_when_others_are_shown_or_nobody_saw_the_last_one()
    {
        _arrivals.Of([With(Alex, 0), With(Sam, 0)]);

        _arrivals.Of([With(Sam, 300)]).Should().BeEmpty();
        _arrivals.Forget();
        _arrivals.Of([With(Sam, 600)]).Should().BeEmpty();
    }
}
