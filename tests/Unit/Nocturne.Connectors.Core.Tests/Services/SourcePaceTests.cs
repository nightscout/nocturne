using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Services;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

public class SourcePaceTests
{
    private const string Address = "share.example.org";
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly SourcePace _pace;

    /// <summary>With the longest jitter each wait is the whole of it.</summary>
    public SourcePaceTests() => _pace = new SourcePace(_clock, () => 1);

    private static SourceConnection Person(int id) => new(new Guid(id, 0, 0, new byte[8]), "dexcom");

    private DateTimeOffset Now => _clock.GetUtcNow();

    private void Answer(params int[] people)
    {
        foreach (var id in people)
        {
            _pace.Asking(Person(id), Address);
            _pace.Answered(Person(id), Now);
        }
    }

    private void Refuse(int id, TimeSpan? retryAfter = null, string address = Address)
    {
        _pace.Asking(Person(id), address);
        _pace.Refused(Person(id), Now, retryAfter);
    }

    [Fact]
    public void AConnectionThatIsAlone_HasNoTurnAndNoHoldOfItsOwnMaking()
    {
        Answer(1);
        var wanted = Now.AddSeconds(123.4);
        _pace.NextTurn(Person(1), wanted).Should().Be(wanted);

        Refuse(1);

        _pace.RetryAt(Person(1)).Should().BeNull("the retry loop and the scheduler keep their own waits");
        _pace.NotBefore(Person(1)).Should().BeNull();
        _pace.Asking(Person(1), Address).Should().BeNull();
    }

    [Fact]
    public void AConnectionThatIsAlone_WaitsAsRetryAfterSays()
    {
        Refuse(1, TimeSpan.FromSeconds(70));

        _pace.RetryAt(Person(1)).Should().Be(Now.AddSeconds(70));
        _pace.Asking(Person(1), Address).Should().Be(Now.AddSeconds(70));

        _clock.Advance(TimeSpan.FromSeconds(70));
        _pace.Asking(Person(1), Address).Should().BeNull();
        _pace.NotBefore(Person(1)).Should().BeNull();
    }

    [Fact]
    public void AnAbsurdRetryAfter_IsNotFollowedForLongerThanAnHour()
    {
        Refuse(1, TimeSpan.FromDays(30));

        _pace.RetryAt(Person(1)).Should().Be(Now + SourcePace.MaxRetryAfter);
    }

    [Fact]
    public void TurnsWantedAtOneTime_AreKeptApartOnAnOpenAddress_AndCostNoneAPlace()
    {
        var people = Enumerable.Range(1, 30).ToArray();
        Answer(people);

        var turns = people.Select(id => _pace.NextTurn(Person(id), Now.AddMinutes(5))).ToList();

        turns.Should().OnlyHaveUniqueItems();
        turns.Should().OnlyContain(turn => turn >= Now.AddMinutes(5) && turn <= Now.AddMinutes(5) + SourcePace.OpenRound);
    }

    [Fact]
    public void OneRefusal_HoldsTheOthersForAShortTime()
    {
        Answer(1, 2, 3);

        Refuse(1);

        _pace.NotBefore(Person(2)).Should().BeOnOrAfter(Now + SourcePace.FirstHold);
        _pace.Asking(Person(3), Address).Should().Be(Now + SourcePace.FirstHold);
        _clock.Advance(SourcePace.FirstHold);
        _pace.NotBefore(Person(2)).Should().BeNull("one refusal does not say that the address is limited");
    }

    [Fact]
    public void ALongRetryAfterOfOneConnection_HoldsTheOthersForAMinuteAtMost()
    {
        Answer(1, 2);

        Refuse(1, TimeSpan.FromMinutes(20));

        _pace.Asking(Person(2), Address).Should().Be(Now + SourcePace.MaxUnprovenHold);
        _pace.RetryAt(Person(1)).Should().BeOnOrAfter(Now.AddMinutes(20));
    }

    [Fact]
    public void AnAccountRefusedAgainAndAgain_NoLongerHoldsTheOthers()
    {
        Answer(1, 2);
        Refuse(1);
        _clock.Advance(TimeSpan.FromMinutes(1));

        Refuse(1);

        _pace.NotBefore(Person(2)).Should().BeNull();
        _pace.RetryAt(Person(1)).Should().BeOnOrAfter(Now + 2 * SourcePace.FirstHold, "it waits longer with each refusal");
    }

    [Fact]
    public void TwoConnectionsRefusedInARow_HoldTheAddressAsRetryAfterSays()
    {
        Answer(1, 2, 3);
        Refuse(1, TimeSpan.FromMinutes(4));
        _clock.Advance(SourcePace.MaxUnprovenHold);

        Refuse(2, TimeSpan.FromMinutes(3));

        _pace.Asking(Person(3), Address).Should().Be(Now.AddMinutes(3));
    }

    [Fact]
    public void ALimitedAddress_SpreadsOneSyncEachOverTheInterval_AndEasesWithTime()
    {
        var people = Enumerable.Range(1, 10).ToArray();
        Answer(people);
        Refuse(1);
        Refuse(2);
        _clock.Advance(SourcePace.FirstHold);
        Refuse(3);
        _clock.Advance(SourcePace.MaxAddressHold);

        Gap().Should().Be(SourcePace.Interval / 10);
        _clock.Advance(SourcePace.EaseAfter);
        Gap().Should().Be(SourcePace.Interval / 20);
        _clock.Advance(SourcePace.EaseAfter);
        Gap().Should().Be(TimeSpan.FromSeconds(3), "the address is taken for open again");

        TimeSpan Gap()
        {
            var turns = people.Select(id => _pace.NextTurn(Person(id), Now.AddMinutes(1))).Order().ToList();
            return turns[1] - turns[0];
        }
    }

    [Fact]
    public void ARefusedConnection_GoesBeforeThoseThatWereAnsweredAfterIt()
    {
        Answer(1);
        _clock.Advance(TimeSpan.FromMinutes(1));
        Answer(2, 3, 4);
        foreach (var id in new[] { 2, 3, 4 })
            _pace.NextTurn(Person(id), Now);

        Refuse(1);

        var refused = _pace.RetryAt(Person(1));
        foreach (var id in new[] { 2, 3, 4 })
            _pace.NotBefore(Person(id)).Should().BeAfter(refused!.Value);
    }

    [Fact]
    public void RequestsRefusedTogether_CountAsOneRefusalOfTheAddress()
    {
        Answer(1, 2, 3, 4);
        var askedAt = Now;
        _clock.Advance(TimeSpan.FromSeconds(1));

        foreach (var id in new[] { 1, 2, 3, 4 })
            _pace.Refused(Person(id), askedAt, null);

        _pace.Asking(Person(1), Address).Should().BeOnOrBefore(Now + SourcePace.FirstHold);
    }

    [Fact]
    public void ALimitOfOneAddress_LeavesTheOthersAlone()
    {
        Answer(1, 2);
        _pace.Asking(Person(3), "eu.example.org");
        _pace.Asking(Person(4), "eu.example.org");

        Refuse(1);
        Refuse(2);

        _pace.NotBefore(Person(3)).Should().BeNull();
    }

    [Fact]
    public void AConnectionNotSeenForLongerThanAnyInterval_NoLongerCounts()
    {
        Answer(1, 2);
        _pace.IsShared(Person(1)).Should().BeTrue();

        _clock.Advance(SourcePace.CountedFor + TimeSpan.FromSeconds(1));
        Answer(1);

        _pace.IsShared(Person(1)).Should().BeFalse();
    }
}
