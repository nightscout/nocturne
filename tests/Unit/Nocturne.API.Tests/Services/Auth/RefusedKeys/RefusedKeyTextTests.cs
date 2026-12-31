using FluentAssertions;
using Nocturne.API.Services.Auth.RefusedKeys;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth.RefusedKeys;

public class RefusedKeyTextTests
{
    private static readonly DateTimeOffset At = new(2026, 8, 17, 12, 0, 0, TimeSpan.Zero);

    private static string Message(int count, params RefusedKeyLine[] lines) =>
        RefusedKeyText.LegacyNotification(new RefusedKeyNotice(count, At, lines)).Message;

    [Fact]
    public void The_v1_message_is_Nightscouts_sentence_then_the_count_and_the_lines()
    {
        Message(14,
            new(new("203.0.113.7", "xDrip+", RefusedKeyKind.RevokedKey, Guid.CreateVersion7(), "Kitchen tablet"), 12),
            new(new("203.0.113.8", null, RefusedKeyKind.UnknownKey, null, null), 1),
            new(new(null, "Trio", RefusedKeyKind.ExpiredAppConnection, Guid.CreateVersion7(), null), 1))
            .Should().Be(
                "A device at IP address 203.0.113.7 attempted authenticating with Nightscout with wrong credentials. "
                + "Check if you have an uploader setup with wrong API_SECRET or token? Refused requests: 14. "
                + "Refused 12 times: 203.0.113.7, xDrip+, revoked key Kitchen tablet. "
                + "Refused 1 time: 203.0.113.8, unknown key. "
                + "Refused 1 time: Trio, expired app connection.");
    }

    [Theory]
    [InlineData(RefusedKeyKind.UnknownKey, "unknown key")]
    [InlineData(RefusedKeyKind.RevokedKey, "revoked key")]
    [InlineData(RefusedKeyKind.ExpiredKey, "expired key")]
    [InlineData(RefusedKeyKind.RevokedAppConnection, "revoked app connection")]
    [InlineData(RefusedKeyKind.ExpiredAppConnection, "expired app connection")]
    [InlineData(RefusedKeyKind.PausedMemberKey, "key of a paused member")]
    [InlineData(RefusedKeyKind.PausedMemberAppConnection, "app connection of a paused member")]
    public void Each_kind_has_its_words(RefusedKeyKind kind, string words) =>
        Message(3, new RefusedKeyLine(new("203.0.113.7", null, kind, null, null), 3)).Should().EndWith($"203.0.113.7, {words}.");

    private static RefusedKeyLine Paused(int count, RefusedKeyKind kind = RefusedKeyKind.PausedMemberKey) =>
        new(new("203.0.113.7", "xDrip+", kind, Guid.CreateVersion7(), "Kitchen tablet"), count);

    [Fact]
    public void The_v1_message_about_paused_members_alone_does_not_send_the_owner_to_the_key()
    {
        Message(3, Paused(2), Paused(1, RefusedKeyKind.PausedMemberAppConnection)).Should().Be(
            "A device at IP address 203.0.113.7 attempted authenticating with Nightscout with the key of a paused member. "
            + "A new key does not help. Refused requests: 3. "
            + "Refused 2 times: 203.0.113.7, xDrip+, key Kitchen tablet of a paused member. "
            + "Refused 1 time: 203.0.113.7, xDrip+, app connection Kitchen tablet of a paused member.");
    }

    [Fact]
    public void The_v1_message_about_a_paused_member_among_others_says_whom_a_new_key_does_not_help()
    {
        Message(3, Paused(2), new RefusedKeyLine(new("203.0.113.8", null, RefusedKeyKind.UnknownKey, null, null), 1)).Should().Be(
            "A device at IP address 203.0.113.7 attempted authenticating with Nightscout with wrong credentials. "
            + "Check if you have an uploader setup with wrong API_SECRET or token? Refused requests: 3. "
            + "A new key does not help a paused member. "
            + "Refused 2 times: 203.0.113.7, xDrip+, key Kitchen tablet of a paused member. "
            + "Refused 1 time: 203.0.113.8, unknown key.");
    }

    [Fact]
    public void A_refusal_without_a_line_can_be_of_a_wrong_key()
    {
        new RefusedKeyNotice(4, At, [Paused(3)]).IsOnlyOfPausedMembers.Should().BeFalse();
        new RefusedKeyNotice(4, At, []).IsOnlyOfPausedMembers.Should().BeFalse();
    }

    [Fact]
    public void The_v1_message_holds_no_markup_and_is_not_cut()
    {
        var message = Message(3, [.. Enumerable.Range(0, 10).Select(i => new RefusedKeyLine(
            new($"203.0.113.{i}", "<img src=x>&" + new string('a', 52), RefusedKeyKind.RevokedKey, null, "<b>" + new string('b', 90)), 1))]);

        message.Should().NotContainAny("<", ">", "&");
        message.Length.Should().BeGreaterThan(1024);
        message.Should().Contain("203.0.113.9");
    }

    [Fact]
    public void The_app_is_plain_text_of_at_most_64_characters()
    {
        RefusedKeyText.AppOf("xDrip+\t\u202e\u2028 2026").Should().Be("xDrip+ 2026");
        RefusedKeyText.AppOf(new string('a', 200)).Should().HaveLength(64);
        RefusedKeyText.AppOf(null).Should().BeNull();
        RefusedKeyText.AppOf("\u0001\u0002").Should().BeNull();
        RefusedKeyText.AppOf("Mozilla/5.0 (Windows NT 10.0) Chrome/120").Should().Be("Chrome on Windows");
    }
}
