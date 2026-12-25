using Nocturne.API.Services.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.V4;

[Trait("Category", "Unit")]
public class AapsModeHistoryTests
{
    private const string Closed = "Closed Loop";
    private const string Open = "Open Loop";
    private const string Stopped = "Loop suspended";
    private const string Suspended = "Pump suspended";
    private const string Disconnected = "Pump disconnected";
    private const int Day = 24 * 60;

    private static readonly DateTime T = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly List<StateSpan> _stored = [];
    private int _stopsThrough = int.MaxValue;

    private static DateTime At(int minutes) => T.AddMinutes(minutes);

    private static PumpSnapshot Status(int at, string? text, string device = "openaps://phone") =>
        new() { Id = Guid.NewGuid(), Timestamp = At(at), CreatedAt = At(at), PumpStatus = text, Device = device };

    private void Stored(StateSpanCategory category, string state, int from, int? to) => _stored.Add(new StateSpan
    {
        Category = category, State = state, StartTimestamp = At(from), EndTimestamp = to is { } end ? At(end) : null,
    });

    /// <summary>Each span to add as "state from-to", an open one with no end, by start.</summary>
    private string Added(int now, params PumpSnapshot[] statuses)
    {
        var history = new AapsModeHistory(
            [.. _stored.Where(s => s.Category == StateSpanCategory.PumpMode)],
            [.. _stored.Where(s => s.Category == StateSpanCategory.LoopSuspension)],
            _stopsThrough == int.MaxValue ? DateTime.MaxValue : At(_stopsThrough));
        foreach (var status in statuses)
            history.Take(status);
        var open = history.Finish(At(now));
        open.Should().OnlyContain(s => s.EndTimestamp == null);
        return string.Join(", ", history.Ended.Concat(open).OrderBy(s => s.StartTimestamp).ThenBy(s => s.State, StringComparer.Ordinal).Select(s =>
            $"{(s.Category == StateSpanCategory.LoopSuspension ? "loop " : "")}{s.State} {Minutes(s.StartTimestamp)}-{(s.EndTimestamp is { } end ? Minutes(end) : "")}"));
    }

    private static string Minutes(DateTime at) => ((int)(at - T).TotalMinutes).ToString();

    [Fact]
    public void EachModeRunsFromItsFirstStatusToTheFirstOfAnother() =>
        Added(40, Status(0, Closed), Status(5, Closed), Status(10, "Low Glucose Suspend"), Status(15, Open),
                Status(20, Disconnected), Status(25, Suspended), Status(30, Stopped), Status(35, Closed))
            .Should().Be("Automatic 0-10, Limited 10-15, Manual 15-20, Off 20-25, Suspended 25-30, loop Suspended 30-35, Automatic 35-");

    [Fact]
    public void AnUnknownTextEndsTheModeAndNoTextDoesNot() =>
        Added(30, Status(0, Closed), Status(5, null), Status(10, Closed), Status(15, "Lazo nuevo"), Status(20, "Lazo nuevo"), Status(25, Closed))
            .Should().Be("Automatic 0-15, Automatic 25-");

    [Fact]
    public void TheTextOfAnotherDeviceEndsNothing() =>
        Added(15, Status(0, Closed), Status(5, "normal", "trio"), Status(10, Closed)).Should().Be("Automatic 0-");

    [Fact]
    public void AnUnknownTextDoesNotSayThatASuspendedPumpDelivers() =>
        Added(20, Status(0, Suspended), Status(5, "Bomba nueva"), Status(10, Suspended), Status(15, Closed))
            .Should().Be("Suspended 0-15, Automatic 15-");

    [Fact]
    public void AModeEndsAtItsLastStatusBeforeADayOfSilence() =>
        Added(3 * Day, Status(0, Closed), Status(5, Closed), Status(5 + Day + 1, Closed), Status(5 + Day + 6, Closed))
            .Should().Be($"Automatic 0-5, Automatic {6 + Day}-{11 + Day}");

    [Fact]
    public void AModeStaysOpenThroughADayWithoutAStatus() =>
        Added(2 * Day, Status(0, Closed), Status(Day, Closed)).Should().Be("Automatic 0-");

    [Theory]
    [InlineData(1, "Suspended 0-1440")]
    [InlineData(2 * Day, "Suspended 0-2880")]
    public void ASuspensionThatNothingEndsHoldsForADay(int last, string expected) =>
        Added(9 * Day, [Status(0, Suspended), .. Enumerable.Range(1, last / (Day / 2)).Select(i => Status(i * Day / 2, Suspended))])
            .Should().Be(expected);

    /// <summary>The readers of delivery end a suspension at a delivery inside it only when it expired.</summary>
    [Theory]
    [InlineData(5, false)]
    [InlineData(2 * Day, true)]
    public void OnlyASuspensionThatASilenceEndedIsMarkedAsExpired(int resumes, bool expired)
    {
        var history = new AapsModeHistory([], [], DateTime.MaxValue);
        history.Take(Status(0, Suspended));
        history.Take(Status(resumes, Closed));

        history.Ended.Should().ContainSingle().Which.EndedByExpiry().Should().Be(expired);
    }

    [Fact]
    public void ASilentStatusEndsASuspensionThatExpired() =>
        Added(9 * Day, Status(0, Suspended), Status(60, null), Status(2 * Day, Closed), Status(2 * Day + 5, Closed))
            .Should().Be($"Suspended 0-60, Automatic {2 * Day}-{2 * Day + 5}");

    [Fact]
    public void NothingIsAddedWhereASpanOfTheLineIsStored()
    {
        Stored(StateSpanCategory.PumpMode, "Automatic", 7, 22);
        Added(40, Status(0, Closed), Status(5, Closed), Status(10, Open), Status(20, Open), Status(25, Open), Status(30, Closed))
            .Should().Be("Automatic 0-7, Manual 25-30, Automatic 30-");
    }

    [Fact]
    public void AModeEndsWhereTheLiveFoldOpenedTheNext()
    {
        Stored(StateSpanCategory.PumpMode, "Manual", 10, null);
        Added(20, Status(0, Closed), Status(5, Closed), Status(10, Open), Status(15, Open)).Should().Be("Automatic 0-10");
    }

    [Fact]
    public void AStoredSpanBetweenTwoStatusesIsNotOverlapped()
    {
        Stored(StateSpanCategory.PumpMode, "Boost", 6, 8);
        Added(20, Status(0, Closed), Status(5, Closed), Status(10, Closed)).Should().Be("Automatic 0-6, Automatic 10-");
    }

    /// <summary>The live fold starts a span at the pump clock, not at the date of the status that opened it.</summary>
    [Theory]
    [InlineData(-3, null, "Automatic 0-10")]
    [InlineData(3, null, "Automatic 0-10")]
    [InlineData(-3, -1, "Automatic 0-10")]
    [InlineData(3, 3, "Automatic 0-10, Manual 15-")]
    public void TheStatusThatOpenedAStoredSpanOpensNoOther(int startMs, int? endMs, string expected)
    {
        var opener = Status(10, Open);
        _stored.Add(new StateSpan
        {
            Category = StateSpanCategory.PumpMode, State = "Manual", OriginalId = PumpModeSpanKeys.Of(opener.Id),
            StartTimestamp = At(10).AddMilliseconds(startMs), EndTimestamp = endMs is { } end ? At(10).AddMilliseconds(end) : null,
        });

        // A start a few milliseconds before the status is in the minute before it.
        Added(20, Status(0, Closed), Status(5, Closed), opener, Status(15, Open)).Replace("0-9", "0-10").Should().Be(expected);
    }

    [Theory]
    [InlineData(30, "Automatic 0-5")]
    [InlineData(31, "Automatic 0-5, loop Suspended 5-5")]
    public void APauseThatStartsJustBeforeItsTreatmentIsLeftToIt(int seconds, string expected)
    {
        _stored.Add(new StateSpan
        {
            Category = StateSpanCategory.LoopSuspension, State = "Suspended", StartTimestamp = At(5).AddSeconds(seconds),
            EndTimestamp = At(20),
        });

        Added(20, Status(0, Closed), Status(5, Stopped), Status(10, Stopped)).Should().Be(expected);
    }

    [Fact]
    public void AnUnknownTextOfTheNewPhoneEndsTheModeOfTheOld() =>
        Added(15, Status(0, Closed), Status(5, Closed, "new"), Status(10, "Lazo nuevo", "new")).Should().Be("Automatic 0-10");

    [Fact]
    public void AStateThatAPersonEndedOpensAgainOnlyAfterAnotherOrASilence()
    {
        _stored.Add(new StateSpan
        {
            Category = StateSpanCategory.PumpMode, State = "Suspended", OriginalId = PumpSuspensionSpanKeys.OfStatus(Guid.NewGuid()),
            StartTimestamp = At(10), EndTimestamp = At(12),
        });

        Added(3 * Day, Status(10, Suspended), Status(15, Suspended), Status(20, Suspended), Status(25, "Bomba nueva"), Status(30, Suspended))
            .Should().BeEmpty();
        Added(40, Status(10, Suspended), Status(15, Suspended), Status(20, Closed), Status(30, Suspended))
            .Should().Be("Automatic 20-30, Suspended 30-");
        Added(2 * Day, Status(10, Suspended), Status(15, Suspended), Status(16 + Day, Suspended)).Should().Be($"Suspended {16 + Day}-");
    }

    [Fact]
    public void AStoredModeHidesNoSuspension()
    {
        Stored(StateSpanCategory.PumpMode, "Automatic", 0, null);
        Added(20, Status(0, Closed), Status(5, Suspended), Status(10, Closed)).Should().Be("Suspended 5-10");
    }

    [Fact]
    public void AStoppedLoopIsAddedOnlyWhereNoTreatmentCoversIt()
    {
        Stored(StateSpanCategory.LoopSuspension, "Suspended", 8, 31);
        Stored(StateSpanCategory.LoopSuspension, "Running", 45, 45);
        Added(70, Status(0, Closed), Status(10, Stopped), Status(30, Stopped), Status(35, Closed), Status(40, Stopped),
                Status(50, Stopped), Status(55, Closed))
            .Should().Be("Automatic 0-10, Automatic 35-40, loop Suspended 40-55, Automatic 55-");
    }

    [Fact]
    public void AStoppedLoopIsNeitherReadAfterTheUpdateNorLeftOpen()
    {
        _stopsThrough = 12;
        Added(40, Status(0, Stopped), Status(10, Stopped), Status(15, Stopped), Status(20, Closed), Status(25, Stopped), Status(30, Stopped))
            .Should().Be("loop Suspended 0-10, Automatic 20-25");
    }

    [Fact]
    public void TheSuspendedFlagOfAnotherUploaderOpensNothingAndItsDeliveryEndsASuspension()
    {
        var suspended = Status(0, "suspended", "trio");
        suspended.Suspended = true;
        var delivers = Status(15, "normal", "trio");
        delivers.Suspended = false;
        Added(20, suspended, Status(5, null), Status(10, Suspended), delivers).Should().Be("Suspended 10-15");
    }
}
