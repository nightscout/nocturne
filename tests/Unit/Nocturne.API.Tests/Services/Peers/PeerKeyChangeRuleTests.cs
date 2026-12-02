using FluentAssertions;
using Nocturne.API.Models.Peers;
using Nocturne.API.Services.Peers;
using Xunit;

namespace Nocturne.API.Tests.Services.Peers;

/// <summary>
/// The rule a peer's keys change by: a key is taken only when a pinned key announced it, and a
/// key nothing pinned accounts for is a reason to suspend.
/// </summary>
public class PeerKeyChangeRuleTests
{
    private const string Address = "https://person.example";

    private static readonly DateTimeOffset At = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed record Key(byte[] Private, PeerJwk Public)
    {
        public static Key New()
        {
            var (privateKey, publicKey) = PeerJws.GenerateKey();
            return new Key(privateKey, publicKey);
        }

        public string Announce(Key next, string address = Address) =>
            PeerKeyAnnouncements.Sign(Private, Public.Kid, address, next.Public, At);
    }

    private static PeerIdentityDocument Document(IEnumerable<Key> keys, params string[] announcements) => new()
    {
        Address = Address,
        ProtocolVersions = [1],
        Keys = keys.Select(k => k.Public).ToList(),
        KeyAnnouncements = announcements,
    };

    /// <summary>The keys of <paramref name="document"/> that nothing in <paramref name="pinned"/> accounts for.</summary>
    private static IReadOnlyList<string> Unannounced(
        PeerIdentityDocument document, out IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> admitted, params Key[] pinned) =>
        PeerDirectory.Unannounced(Address, pinned.Select(k => k.Public).ToList(), [], document, out admitted);

    [Fact]
    public void TheKeysThatCountAreTheKeysInUseTheKeysShownAndEveryKeyThatAnnouncedOne()
    {
        var first = Key.New();
        var second = Key.New();
        var third = Key.New();
        var dropped = Key.New();
        var between = Key.New();
        var next = Key.New();
        var aside = Key.New();
        var row = new Nocturne.Infrastructure.Data.Entities.PeerEntity
        {
            Address = Address,
            Keys =
            [
                Row(first, under: null, retired: true),
                Row(second, under: first, retired: true),
                Row(third, under: second, retired: false),
                Row(dropped, under: null, retired: true),
            ],
        };
        var none = new Dictionary<string, PeerKeyAnnouncements.Admitted>();
        var admitted = new Dictionary<string, PeerKeyAnnouncements.Admitted>
        {
            [between.Public.Kid] = new(between.Public, third.Public.Kid),
            [next.Public.Kid] = new(next.Public, between.Public.Kid),
            [aside.Public.Kid] = new(aside.Public, third.Public.Kid),
        };

        PeerDirectory.KeysThatCount(row, null, none).Should().BeEquivalentTo(
            [third.Public.Kid, second.Public.Kid, first.Public.Kid],
            "a retired key counts as the ancestor of a key in use, and one the peer dropped leads to none");
        PeerDirectory.KeysThatCount(row, Document([dropped]), none).Should().Contain(
            dropped.Public.Kid, "a document that lists the dropped key presents it");
        PeerDirectory.KeysThatCount(null, Document([next]), none).Should().BeEquivalentTo([next.Public.Kid]);
        PeerDirectory.KeysThatCount(row, Document([next]), admitted).Should().BeEquivalentTo(
            [third.Public.Kid, second.Public.Kid, first.Public.Kid, next.Public.Kid, between.Public.Kid],
            "a key the announcements admit counts where it led to a listed key, and one that led to none does not");
    }

    [Fact]
    public void AReinstatementCountsTheListedKeysAndWhatLedToThemAndNoOtherKeyHeld()
    {
        var first = Key.New();
        var second = Key.New();
        var inUse = Key.New();
        var fresh = Key.New();
        var row = new Nocturne.Infrastructure.Data.Entities.PeerEntity
        {
            Address = Address,
            Keys =
            [
                Row(first, under: null, retired: true),
                Row(second, under: first, retired: true),
                Row(inUse, under: second, retired: false),
            ],
        };
        var none = new Dictionary<string, PeerKeyAnnouncements.Admitted>();

        PeerDirectory.KeysThatCount(row, Document([fresh]), none, startingOver: true)
            .Should().BeEquivalentTo([fresh.Public.Kid], "the keys it is leaving are not what the operator accepts");
        PeerDirectory.KeysThatCount(row, Document([second, fresh]), none, startingOver: true)
            .Should().BeEquivalentTo(
                [fresh.Public.Kid, second.Public.Kid, first.Public.Kid],
                "a key taken back brings the key stored as having announced it");
        PeerDirectory.KeysThatCount(row, Document([fresh], inUse.Announce(fresh)), none, startingOver: true)
            .Should().BeEquivalentTo(
                [fresh.Public.Kid, inUse.Public.Kid, second.Public.Kid, first.Public.Kid],
                "a key the document says a held key announced is that key's descendant, and its ancestors'");
    }

    [Fact]
    public void WhatAnnouncedAKeyIsReadFromItsStoredRowThenAVerifiedAnnouncementThenAClaim()
    {
        var stored = Key.New();
        var verified = Key.New();
        var claimed = Key.New();
        var key = Key.New();
        var document = Document([key], claimed.Announce(key));
        var none = new Dictionary<string, PeerKeyAnnouncements.Admitted>();
        var admitted = new Dictionary<string, PeerKeyAnnouncements.Admitted>
        {
            [key.Public.Kid] = new(key.Public, verified.Public.Kid),
        };
        Nocturne.Infrastructure.Data.Entities.PeerEntity Held(Key? under) => new()
        {
            Address = Address, Keys = [Row(key, under, retired: false)],
        };

        PeerDirectory.KeysThatCount(Held(stored), document, admitted).Should().BeEquivalentTo(
            [key.Public.Kid, stored.Public.Kid], "a parent stored with the key stands over what any document says");
        PeerDirectory.KeysThatCount(Held(null), document, admitted).Should().BeEquivalentTo(
            [key.Public.Kid, verified.Public.Kid], "an announcement a held key signed stands over one that only names its signer");
        PeerDirectory.KeysThatCount(Held(null), document, none).Should().BeEquivalentTo(
            [key.Public.Kid, claimed.Public.Kid], "with nothing better, the document is taken at its word");
    }

    [Fact]
    public void AKeyHeldAsRetiredIsNotAdmittedAgainAndAnnouncesNothing()
    {
        var inUse = Key.New();
        var retired = Key.New();
        var next = Key.New();
        var document = Document([inUse, next], inUse.Announce(retired), retired.Announce(next));

        PeerKeyAnnouncements.Follow(Address, [inUse.Public], document.KeyAnnouncements).Keys.Should().BeEquivalentTo(
            [retired.Public.Kid, next.Public.Kid], "to a server that never held the key between, the chain is whole");
        PeerDirectory.Unannounced(Address, [inUse.Public], [retired.Public.Kid], document, out var admitted)
            .Should().Equal([next.Public.Kid], "whoever holds a key the peer retired cannot announce a key with it");
        admitted.Should().BeEmpty();
    }

    [Fact]
    public void AnAnnouncementSignedUnderWhatIsNotAKeyIdIsNotRead()
    {
        var stranger = Key.New();
        var shown = Key.New();
        var oversized = PeerKeyAnnouncements.Sign(stranger.Private, new string('k', 200), Address, shown.Public, At);
        var none = new Dictionary<string, PeerKeyAnnouncements.Admitted>();

        PeerKeyAnnouncements.Claimed(Address, [oversized]).Should().BeEmpty("the signer's id would be stored as a key id");
        PeerDirectory.KeysThatCount(null, Document([shown], oversized), none).Should().BeEquivalentTo([shown.Public.Kid]);
    }

    [Fact]
    public void AFirstPinOfTheLargestDocumentFitsInWhatOnePeerMayHave() =>
        (PeerIdentityDocumentCheck.MaxKeys + PeerKeyAnnouncements.MaxPerDocument)
            .Should().BeLessThanOrEqualTo(PeerDirectory.MaxKeysPerPeer);

    [Fact]
    public void WhatADocumentSaysAnnouncedItsKeysCountsWithNoSignatureChecked()
    {
        var blocked = Key.New();
        var stranger = Key.New();
        var between = Key.New();
        var shown = Key.New();
        var forged = PeerKeyAnnouncements.Sign(stranger.Private, blocked.Public.Kid, Address, between.Public, At);
        var document = Document([shown], between.Announce(shown), forged);
        var none = new Dictionary<string, PeerKeyAnnouncements.Admitted>();

        PeerKeyAnnouncements.Follow(Address, [blocked.Public], document.KeyAnnouncements).Should().BeEmpty(
            "nothing is trusted on a claim");
        PeerDirectory.KeysThatCount(null, document, none).Should().BeEquivalentTo(
            [shown.Public.Kid, between.Public.Kid, blocked.Public.Kid],
            "a server that says a key led to its own is judged with that key");
        PeerDirectory.KeysThatCount(null, document with { Address = "not an address" }, none)
            .Should().BeEquivalentTo([shown.Public.Kid]);
    }

    private static Nocturne.Infrastructure.Data.Entities.PeerKeyEntity Row(Key key, Key? under, bool retired) => new()
    {
        KeyId = key.Public.Kid,
        PublicJwk = System.Text.Json.JsonSerializer.Serialize(key.Public),
        AnnouncedUnderKeyId = under?.Public.Kid,
        RetiredAt = retired ? At.UtcDateTime : null,
    };

    [Fact]
    public void AKeyThatWasPinnedAndRetiredIsNoChangeAndAnnouncesNothing()
    {
        var retired = Key.New();
        var inUse = Key.New();
        var next = Key.New();

        PeerDirectory.Unannounced(Address, [inUse.Public], [retired.Public.Kid], Document([retired, inUse]), out _)
            .Should().BeEmpty();
        PeerDirectory.Unannounced(
                Address, [inUse.Public], [retired.Public.Kid], Document([inUse, next], retired.Announce(next)), out var admitted)
            .Should().Equal(next.Public.Kid);
        admitted.Should().BeEmpty();
    }

    [Fact]
    public void TheSameKeysAreNoChange()
    {
        var key = Key.New();

        Unannounced(Document([key]), out var admitted, key).Should().BeEmpty();
        admitted.Should().BeEmpty();
    }

    [Fact]
    public void AKeyAPinnedKeyAnnouncedIsAdmittedUnderIt()
    {
        var first = Key.New();
        var second = Key.New();

        Unannounced(Document([first, second], first.Announce(second)), out var admitted, first).Should().BeEmpty();

        admitted.Should().ContainKey(second.Public.Kid)
            .WhoseValue.Should().Be(new PeerKeyAnnouncements.Admitted(second.Public, first.Public.Kid));
    }

    [Fact]
    public void AKeyNothingAnnouncedSuspends()
    {
        var first = Key.New();
        var second = Key.New();

        Unannounced(Document([first, second]), out _, first).Should().Equal(second.Public.Kid);
        Unannounced(Document([second]), out _, first).Should().Equal(second.Public.Kid);
    }

    [Fact]
    public void AKeyAnnouncedByAKeyThatIsNotPinnedSuspends()
    {
        var pinned = Key.New();
        var stranger = Key.New();
        var next = Key.New();

        Unannounced(Document([pinned, next], stranger.Announce(next)), out var admitted, pinned)
            .Should().Equal(next.Public.Kid);
        admitted.Should().BeEmpty();
    }

    [Fact]
    public void AnAnnouncementSignedByAnotherKeyUnderThePinnedKeysNameSuspends()
    {
        var pinned = Key.New();
        var stranger = Key.New();
        var next = Key.New();
        var forged = PeerKeyAnnouncements.Sign(stranger.Private, pinned.Public.Kid, Address, next.Public, At);

        Unannounced(Document([pinned, next], forged), out _, pinned).Should().Equal(next.Public.Kid);
    }

    [Fact]
    public void AnAnnouncementMadeForAnotherServerAdmitsNothing()
    {
        var first = Key.New();
        var second = Key.New();

        Unannounced(Document([first, second], first.Announce(second, "https://elsewhere.example")), out _, first)
            .Should().Equal(second.Public.Kid);
    }

    [Fact]
    public void AnnouncementsAreFollowedThroughAKeyTheDocumentNoLongerLists()
    {
        var first = Key.New();
        var second = Key.New();
        var third = Key.New();

        // Listed out of order: the chain is found whatever order the document gives it in.
        Unannounced(Document([third], second.Announce(third), first.Announce(second)), out var admitted, first)
            .Should().BeEmpty();

        admitted[third.Public.Kid].UnderKeyId.Should().Be(second.Public.Kid);
    }

    [Fact]
    public void WhatIsNotAnAnnouncementIsPassedOver()
    {
        var first = Key.New();
        var second = Key.New();
        var requestToken = PeerJws.Sign(first.Private, first.Public.Kid, PeerProtocol.RequestTokenType, new { });

        Unannounced(Document([first, second], "not a token", requestToken, first.Announce(second)), out _, first)
            .Should().BeEmpty();
        Unannounced(Document([first, second], "not a token", requestToken), out _, first)
            .Should().Equal(second.Public.Kid);
    }

    [Fact]
    public void ADocumentIsWellFormedOnlyWithAnAddressAVersionAndValidDistinctKeys()
    {
        var key = Key.New();
        var document = Document([key]);

        PeerIdentityDocumentCheck.IsWellFormed(document).Should().BeTrue();
        PeerIdentityDocumentCheck.IsWellFormed(null).Should().BeFalse();
        PeerIdentityDocumentCheck.IsWellFormed(document with { Address = "http://person.example" }).Should().BeFalse();
        PeerIdentityDocumentCheck.IsWellFormed(document with { ProtocolVersions = [] }).Should().BeFalse();
        PeerIdentityDocumentCheck.IsWellFormed(document with { Keys = [] }).Should().BeFalse();
        PeerIdentityDocumentCheck.IsWellFormed(document with { Keys = [key.Public, key.Public] }).Should().BeFalse();
        PeerIdentityDocumentCheck.IsWellFormed(document with { Keys = [key.Public with { Alg = "RS256" }] }).Should().BeFalse();
        PeerIdentityDocumentCheck.IsWellFormed(document with { KeyAnnouncements = null! }).Should().BeFalse();
        PeerIdentityDocumentCheck
            .IsWellFormed(document with
            {
                Keys = Enumerable.Range(0, PeerIdentityDocumentCheck.MaxKeys + 1).Select(_ => Key.New().Public).ToList(),
            })
            .Should().BeFalse();
    }

    [Fact]
    public void TheNewestVersionBothSidesSpeakIsChosen()
    {
        PeerProtocol.Negotiate([1]).Should().Be(1);
        PeerProtocol.Negotiate([0, 1, 7]).Should().Be(1);
        PeerProtocol.Negotiate([2, 3]).Should().BeNull();
        PeerProtocol.Negotiate([]).Should().BeNull();
    }
}
