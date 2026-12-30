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
            _pace.NotBefore(Person(id));
            _pace.Asking(Person(id), Address);
            _pace.Answered(Person(id), Now);
            _pace.NextTurn(Person(id), Now);
        }
    }

    /// <summary>A scheduled sync, once its turn is there, that ends on a 429.</summary>
    private void Refuse(int id, TimeSpan? retryAfter = null)
    {
        while (_pace.NotBefore(Person(id)) is { } turn)
            _clock.SetUtcNow(turn);
        _pace.Asking(Person(id), Address);
        _pace.Refused(Person(id), Now, retryAfter);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(70)]
    public void ATenantThatIsAlone_HasNoTurnAndNoHold(int? retryAfterSeconds)
    {
        var second = Person(1) with { ConnectorId = "gluroo" };
        Answer(1);
        _pace.Asking(second, Address);
        var wanted = Now.AddSeconds(123.4);
        _pace.NextTurn(Person(1), wanted).Should().Be(wanted);

        Refuse(1, retryAfterSeconds is { } wait ? TimeSpan.FromSeconds(wait) : null);

        _pace.RetryAt(Person(1)).Should().BeNull("the retry loop and the scheduler keep their own waits");
        _pace.NotBefore(Person(1)).Should().BeNull();
        _pace.NotBefore(second).Should().BeNull();
        _pace.Asking(Person(1), Address).Should().BeFalse();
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
        _clock.Advance(SourcePace.FirstHold);
        _pace.NotBefore(Person(3)).Should().BeNull("one refusal does not say that the address is limited");
    }

    [Fact]
    public void ALongRetryAfterOfOneConnection_HoldsTheOthersForHalfAMinuteAtMost_AndItselfForAQuarterAtMost()
    {
        Answer(1, 2);

        Refuse(1, TimeSpan.FromDays(1));

        _pace.RetryAt(Person(1)).Should().BeOnOrAfter(Now + SourcePace.MaxRetryAfter).And.BeBefore(Now.AddMinutes(16));
        _clock.Advance(SourcePace.MaxUnprovenHold);
        _pace.NotBefore(Person(2)).Should().BeNull();
    }

    /// <summary>Also when each of its syncs gets some answers before the refusal.</summary>
    [Fact]
    public void AnAccountRefusedAgainAndAgain_WaitsLongerEachTime_AndNoLongerHoldsTheOthers()
    {
        Answer(1, 2);
        var waits = new List<TimeSpan>();
        for (var sync = 0; sync < 8; sync++)
        {
            while (_pace.NotBefore(Person(1)) is { } turn)
                _clock.SetUtcNow(turn);
            _pace.Asking(Person(1), Address);
            _pace.Answered(Person(1), Now);
            _pace.Refused(Person(1), Now, null);
            _pace.Refused(Person(1), Now, null);

            waits.Add(_pace.RetryAt(Person(1))!.Value - Now);
            if (sync > 0)
                _pace.NotBefore(Person(2)).Should().BeNull();
        }

        waits.Should().BeInAscendingOrder();
        waits[2].Should().BeGreaterThan(3 * SourcePace.FirstHold);
        waits[^1].Should().BeGreaterThanOrEqualTo(SourcePace.MaxRetryAfter);
    }

    [Fact]
    public void ASyncThatMetNoLimit_EndsTheConnectionsOwnHoldAndCount()
    {
        Answer(1, 2);
        Refuse(1);
        Refuse(1);
        Answer(2);
        while (_pace.NotBefore(Person(1)) is { } turn)
            _clock.SetUtcNow(turn);
        Answer(1);

        _pace.RetryAt(Person(1)).Should().BeNull();
        Refuse(1);

        _pace.RetryAt(Person(1)).Should().BeOnOrBefore(Now + SourcePace.FirstHold + SourcePace.MaxOpenSlot);
    }

    /// <summary>A sync of several requests needs more than the wait for the next one.</summary>
    [Fact]
    public void AShortRetryAfterThatDidNotHelp_IsNotFollowedAlone()
    {
        Answer(1, 2);
        for (var sync = 0; sync < 4; sync++)
            Refuse(1, TimeSpan.FromSeconds(5));

        _pace.RetryAt(Person(1)).Should().BeOnOrAfter(Now + 8 * SourcePace.FirstHold);
    }

    /// <summary>A sync that brought its data comes back when it wants to, or glucose would wait for what is limited.</summary>
    [Fact]
    public void ALimitMetByASyncThatBroughtItsData_DoesNotHoldItsNextTurn()
    {
        Answer(1, 2);
        Refuse(1, TimeSpan.FromMinutes(14));
        var wanted = Now.AddMinutes(5);

        _pace.NextTurn(Person(1), wanted).Should().BeOnOrBefore(wanted + SourcePace.MaxOpenSlot);
        _clock.Advance(TimeSpan.FromMinutes(5) + SourcePace.MaxOpenSlot);

        _pace.NotBefore(Person(1)).Should().BeNull();
    }

    [Fact]
    public void TwoTenantsRefusedInARow_HoldTheAddressAsRetryAfterSays()
    {
        Answer(1, 2, 3);
        Refuse(1, TimeSpan.FromMinutes(4));
        Refuse(2, TimeSpan.FromMinutes(3));

        _pace.NotBefore(Person(3)).Should().BeOnOrAfter(Now.AddMinutes(3));
    }

    /// <summary>A few of many are the accounts' own limits; a quarter of them, or three in a row, the address's.</summary>
    [Theory]
    [InlineData(12, 2, true, false)]
    [InlineData(12, 3, true, true)]
    [InlineData(40, 9, true, false)]
    [InlineData(40, 10, true, true)]
    [InlineData(40, 2, false, false)]
    [InlineData(40, 3, false, true)]
    public void OnlyRefusalsOfMany_OrInARow_SpreadTheSlots(int tenants, int refused, bool othersAnswered, bool spread)
    {
        Answer([.. Enumerable.Range(1, tenants)]);
        for (var id = 1; id <= refused; id++)
        {
            Refuse(id);
            if (othersAnswered)
                _pace.Answered(Person(tenants), Now);
        }

        _clock.Advance(SourcePace.MaxAddressHold);
        var wanted = Now.AddMinutes(1);
        var first = _pace.NextTurn(Person(tenants), wanted);
        var second = _pace.NextTurn(Person(tenants - 1), wanted);

        (second - first).Should().Be(spread ? SourcePace.Interval / (2 * tenants) : SourcePace.OpenRound / tenants);
    }

    /// <summary>Whoever saves settings and syncs by hand over and over must not hold everyone else.</summary>
    [Fact]
    public void ATenantThatSavesAndSyncsAgainAndAgain_HoldsTheOthersOnce()
    {
        Answer(1, 2, 3, 4, 5);
        var heldSyncs = 0;
        for (var i = 0; i < 20; i++)
        {
            _pace.Invalidate("dexcom", Person(1).TenantId);
            _pace.Asking(Person(1), Address);
            _pace.Refused(Person(1), Now, TimeSpan.FromMinutes(1), scheduled: false);
            _clock.Advance(TimeSpan.FromSeconds(20));
            if (_pace.NotBefore(Person(2)) is not null)
                heldSyncs++;
        }

        heldSyncs.Should().Be(1);
    }

    [Fact]
    public void ALimitedSyncByHand_DoesNotPutOffTheScheduledOnes()
    {
        Answer(1, 2);
        _pace.Asking(Person(1), Address);
        _pace.Refused(Person(1), Now, TimeSpan.FromMinutes(14), scheduled: false);
        _clock.Advance(SourcePace.MaxUnprovenHold);

        _pace.RetryAt(Person(1)).Should().BeNull();
        _pace.NotBefore(Person(1)).Should().BeNull();
    }

    [Fact]
    public void TwoConnectionsOfOneTenant_DoNotSpeakForTheAddress()
    {
        Answer(1, 2, 3);
        var second = Person(1) with { ConnectorId = "gluroo" };
        Refuse(1);
        _pace.Asking(second, Address);
        _pace.Refused(second, Now, null);
        _clock.Advance(SourcePace.MaxUnprovenHold);

        _pace.NotBefore(Person(3)).Should().BeNull("a limited address would give it a slot");
    }

    [Fact]
    public void ALimitedAddress_SpreadsOneSyncEachOverTheInterval_AndEasesWithTime()
    {
        var people = Enumerable.Range(1, 10).ToArray();
        Answer(people);
        Refuse(1);
        Refuse(2);
        Refuse(3);
        Refuse(4);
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
    public void ARefusedConnection_GoesBeforeThoseThatWorkedAfterIt()
    {
        Answer(2, 3, 4);
        Answer(1);
        _clock.Advance(TimeSpan.FromMinutes(1));
        Answer(2, 3, 4);

        Refuse(1);

        var refused = _pace.RetryAt(Person(1));
        foreach (var id in new[] { 2, 3, 4 })
            _pace.NotBefore(Person(id)).Should().BeAfter(refused!.Value);
    }

    /// <summary>
    /// A sync that signs in first sends several requests, which a full line would never leave room for. An
    /// account that is refused at once takes no more than its slot, and one refused for long seldom does.
    /// </summary>
    [Theory]
    [InlineData(true, 3, true)]
    [InlineData(true, SourcePace.MaxRoomySyncs + 1, false)]
    [InlineData(true, SourcePace.MaxRoomySyncs + SourcePace.RoomyEvery, true)]
    [InlineData(false, 3, false)]
    public void OnlyAConnectionAnsweredBeforeItsLimits_HasFreeSlotsBeforeItsTurn(bool answeredFirst, int limitedSyncs, bool hasRoom)
    {
        var people = Enumerable.Range(1, 12).ToArray();
        Answer(people);
        for (var sync = 0; sync < limitedSyncs; sync++)
        {
            Refuse(1);
            Answer([.. people.Skip(1)]);
        }

        if (answeredFirst)
            _pace.Answered(Person(1), Now);
        foreach (var id in new[] { 2, 3, 4 })
            Refuse(id);

        var far = Now.AddMinutes(20);
        var slot = -(_pace.NextTurn(Person(5), far) - _pace.NextTurn(Person(6), far));
        var turn = _pace.NextTurn(Person(1), Now.AddMinutes(10));
        var justBefore = _pace.NextTurn(Person(7), turn - slot);

        slot.Should().BeGreaterThan(SourcePace.MaxOpenSlot, "the address is limited");
        justBefore.Should().Be(hasRoom ? turn + slot : turn - slot);
    }

    [Fact]
    public void RequestsRefusedTogether_CountAsOneRefusalOfTheAddress()
    {
        Answer(1, 2, 3, 4, 5);
        var askedAt = Now;
        _clock.Advance(TimeSpan.FromSeconds(1));

        foreach (var id in new[] { 1, 2, 3, 4 })
            _pace.Refused(Person(id), askedAt, null);

        _pace.NotBefore(Person(5)).Should().BeBefore(Now + 4 * SourcePace.FirstHold, "the hold is the first, not the third");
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
    public void NewSettings_OweNothingToTheHoldOfTheOldOnes()
    {
        Answer(1, 2, 3);
        Refuse(1, TimeSpan.FromMinutes(10));

        _pace.Invalidate("Dexcom", Person(1).TenantId);

        _pace.NotBefore(Person(1)).Should().BeNull();
        _pace.NotBefore(Person(2)).Should().NotBeNull("the address is still held for the others");
    }

    [Fact]
    public void AConnectionOrAddressNotSeenForLongerThanAnyInterval_IsForgotten()
    {
        Answer(1, 2);
        _pace.Asking(Person(1), Address).Should().BeTrue();
        _pace.Asking(Person(3), "old.example.org");

        _clock.Advance(SourcePace.CountedFor + TimeSpan.FromSeconds(1));

        _pace.Asking(Person(1), Address).Should().BeFalse();
        _pace.Asking(Person(3), "new.example.org");
        _pace.AddressCount.Should().Be(2);
    }
}
