using FluentAssertions;
using Nocturne.API.Models.Peers;
using Nocturne.API.Services.Peers;
using Nocturne.Core.Models.Peers;
using Xunit;

namespace Nocturne.API.Tests.Services.Peers;

/// <summary>
/// The rule a peer's keys change by: a key is taken only when a pinned key announced it, and a
/// document nothing pinned accounts for is a reason to suspend.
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

    private static PeerSuspensionReason? Judge(
        PeerIdentityDocument document, out IReadOnlyDictionary<string, PeerKeyAnnouncements.Admitted> admitted, params Key[] pinned) =>
        PeerDirectory.UnannouncedChange(Address, pinned.Select(k => k.Public).ToList(), document, out admitted);

    [Fact]
    public void TheSameKeysAreNoChange()
    {
        var key = Key.New();

        Judge(Document([key]), out var admitted, key).Should().BeNull();
        admitted.Should().BeEmpty();
    }

    [Fact]
    public void AKeyAPinnedKeyAnnouncedIsAdmittedUnderIt()
    {
        var first = Key.New();
        var second = Key.New();

        Judge(Document([first, second], first.Announce(second)), out var admitted, first).Should().BeNull();

        admitted.Should().ContainKey(second.Public.Kid)
            .WhoseValue.Should().Be(new PeerKeyAnnouncements.Admitted(second.Public, first.Public.Kid));
    }

    [Fact]
    public void AKeyNothingAnnouncedSuspends()
    {
        var first = Key.New();
        var second = Key.New();

        Judge(Document([first, second]), out _, first).Should().Be(PeerSuspensionReason.KeyChanged);
        Judge(Document([second]), out _, first).Should().Be(PeerSuspensionReason.KeyChanged);
    }

    [Fact]
    public void AKeyAnnouncedByAKeyThatIsNotPinnedSuspends()
    {
        var pinned = Key.New();
        var stranger = Key.New();
        var next = Key.New();

        Judge(Document([pinned, next], stranger.Announce(next)), out var admitted, pinned)
            .Should().Be(PeerSuspensionReason.KeyChanged);
        admitted.Should().BeEmpty();
    }

    [Fact]
    public void AnAnnouncementSignedByAnotherKeyUnderThePinnedKeysNameSuspends()
    {
        var pinned = Key.New();
        var stranger = Key.New();
        var next = Key.New();
        var forged = PeerKeyAnnouncements.Sign(stranger.Private, pinned.Public.Kid, Address, next.Public, At);

        Judge(Document([pinned, next], forged), out _, pinned).Should().Be(PeerSuspensionReason.KeyChanged);
    }

    [Fact]
    public void AnAnnouncementMadeForAnotherServerAdmitsNothing()
    {
        var first = Key.New();
        var second = Key.New();

        Judge(Document([first, second], first.Announce(second, "https://elsewhere.example")), out _, first)
            .Should().Be(PeerSuspensionReason.KeyChanged);
    }

    [Fact]
    public void AnnouncementsAreFollowedThroughAKeyTheDocumentNoLongerLists()
    {
        var first = Key.New();
        var second = Key.New();
        var third = Key.New();

        // Listed out of order: the chain is found whatever order the document gives it in.
        Judge(Document([third], second.Announce(third), first.Announce(second)), out var admitted, first)
            .Should().BeNull();

        admitted[third.Public.Kid].UnderKeyId.Should().Be(second.Public.Kid);
    }

    [Fact]
    public void WhatIsNotAnAnnouncementIsPassedOver()
    {
        var first = Key.New();
        var second = Key.New();
        var requestToken = PeerJws.Sign(first.Private, first.Public.Kid, PeerProtocol.RequestTokenType, new { });

        Judge(Document([first, second], "not a token", requestToken, first.Announce(second)), out _, first)
            .Should().BeNull();
        Judge(Document([first, second], "not a token", requestToken), out _, first)
            .Should().Be(PeerSuspensionReason.KeyChanged);
    }

    [Fact]
    public void ADocumentThatNamesAnotherAddressSuspends()
    {
        var key = Key.New();

        Judge(Document([key]) with { Address = "https://moved.example" }, out _, key)
            .Should().Be(PeerSuspensionReason.AddressChanged);
        Judge(Document([key]) with { Address = "not an address" }, out _, key)
            .Should().Be(PeerSuspensionReason.AddressChanged);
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
