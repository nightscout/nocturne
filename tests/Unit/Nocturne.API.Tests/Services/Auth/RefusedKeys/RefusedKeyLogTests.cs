using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Auth.RefusedKeys;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth.RefusedKeys;

public class RefusedKeyLogTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 8, 17, 12, 0, 0, TimeSpan.Zero));
    private readonly RefusedKeyLog _log;

    public RefusedKeyLogTests() => _log = new RefusedKeyLog(_clock);

    private static RefusedKeySource From(string address, string? label = null) =>
        new(address, "xDrip+", label is null ? RefusedKeyKind.UnknownKey : RefusedKeyKind.RevokedKey, null, label);

    private void Refuse(int times = 1, string address = "203.0.113.7")
    {
        for (var i = 0; i < times; i++)
            _log.Record(Tenant, From(address), _clock.GetUtcNow());
    }

    [Fact]
    public void The_third_refusal_in_an_hour_opens_the_notice_with_the_first_three_counted()
    {
        Refuse();
        _clock.Advance(TimeSpan.FromMinutes(30));
        Refuse();
        _log.GetOpen(Tenant).Should().BeNull();
        _clock.Advance(TimeSpan.FromMinutes(30));
        Refuse(address: "203.0.113.8");

        var notice = _log.GetOpen(Tenant)!;
        notice.Count.Should().Be(3);
        notice.LastRefusedAt.Should().Be(_clock.GetUtcNow());
        notice.Lines.Select(l => (l.Source.Address, l.Count)).Should().Equal(("203.0.113.8", 1), ("203.0.113.7", 2));
        _log.GetOpen(Guid.CreateVersion7()).Should().BeNull();
    }

    [Theory]
    [InlineData(61)]
    [InlineData(31)]
    public void Refusals_that_never_come_three_in_an_hour_never_open_it(int minutesApart)
    {
        for (var i = 0; i < 20; i++)
        {
            Refuse();
            _log.GetOpen(Tenant).Should().BeNull();
            _clock.Advance(TimeSpan.FromMinutes(minutesApart));
        }
    }

    private void RefusePaused(string address, RefusedKeyKind kind = RefusedKeyKind.PausedMemberKey) =>
        _log.Record(Tenant, new RefusedKeySource(address, "xDrip+", kind, null, "Their phone"), _clock.GetUtcNow());

    [Fact]
    public void A_paused_member_who_changes_address_stays_all_the_notice_is_about()
    {
        for (var i = 0; i <= RefusedKeyLog.MaxLines; i++)
            RefusePaused($"203.0.113.{i}", i % 2 == 0 ? RefusedKeyKind.PausedMemberKey : RefusedKeyKind.PausedMemberAppConnection);

        var notice = _log.GetOpen(Tenant)!;
        notice.Lines.Should().HaveCount(RefusedKeyLog.MaxLines);
        notice.IsOnlyOfPausedMembers.Should().BeTrue();
    }

    [Fact]
    public void A_paused_member_stays_in_the_notice_when_others_take_every_line()
    {
        RefusePaused("203.0.113.100");
        for (var i = 0; i < RefusedKeyLog.MaxLines; i++)
            Refuse(address: $"203.0.113.{i}");

        var notice = _log.GetOpen(Tenant)!;
        notice.Lines.Should().NotContain(l => l.Source.Kind == RefusedKeyKind.PausedMemberKey);
        notice.PausedCount.Should().Be(1);
        notice.IsOnlyOfPausedMembers.Should().BeFalse();
    }

    [Fact]
    public void A_refusal_without_a_line_can_be_of_a_wrong_key_and_a_new_notice_forgets_the_paused_member()
    {
        for (var i = 0; i < RefusedKeyLog.OpensAt; i++)
            RefusePaused("203.0.113.7");
        _log.Record(Tenant, source: null, _clock.GetUtcNow());
        _log.GetOpen(Tenant)!.IsOnlyOfPausedMembers.Should().BeFalse();

        _clock.Advance(RefusedKeyLog.Lifetime);
        Refuse(RefusedKeyLog.OpensAt);

        _log.GetOpen(Tenant)!.PausedCount.Should().Be(0);
    }

    [Fact]
    public void It_closes_8_hours_after_the_last_refusal_and_counts_from_the_start_again()
    {
        Refuse(3);
        _clock.Advance(TimeSpan.FromHours(7));
        Refuse();
        _clock.Advance(TimeSpan.FromHours(8) - TimeSpan.FromSeconds(1));
        _log.GetOpen(Tenant)!.Count.Should().Be(4);
        _clock.Advance(TimeSpan.FromSeconds(1));
        _log.GetOpen(Tenant).Should().BeNull();

        Refuse(2, "203.0.113.9");
        _log.GetOpen(Tenant).Should().BeNull();
        Refuse(address: "203.0.113.9");

        var again = _log.GetOpen(Tenant)!;
        again.Count.Should().Be(3);
        again.Lines.Should().ContainSingle().Which.Source.Address.Should().Be("203.0.113.9");
    }

    [Fact]
    public void The_eleventh_line_removes_the_oldest_and_a_repeat_moves_its_line_up()
    {
        for (var i = 1; i <= 10; i++)
            Refuse(address: $"203.0.113.{i}");
        Refuse(address: "203.0.113.1");
        Refuse(address: "203.0.113.11");

        var notice = _log.GetOpen(Tenant)!;

        notice.Count.Should().Be(12);
        notice.Lines.Should().HaveCount(10);
        notice.Lines.Take(2).Select(l => (l.Source.Address, l.Count)).Should().Equal(("203.0.113.11", 1), ("203.0.113.1", 2));
        notice.Lines.Should().NotContain(l => l.Source.Address == "203.0.113.2");
    }

    [Fact]
    public void Two_old_keys_with_one_label_are_two_lines()
    {
        foreach (var grant in new[] { Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7() })
            _log.Record(Tenant, From("203.0.113.7", "Phone") with { GrantId = grant }, _clock.GetUtcNow());

        _log.GetOpen(Tenant)!.Lines.Should().HaveCount(3);
    }

    [Fact]
    public void A_refusal_without_a_source_counts_without_a_line()
    {
        Refuse(3);
        _log.Record(Tenant, null, _clock.GetUtcNow());

        var notice = _log.GetOpen(Tenant)!;
        notice.Count.Should().Be(4);
        notice.Lines.Should().ContainSingle().Which.Count.Should().Be(3);
    }

    [Fact]
    public void Cleared_from_the_v1_list_it_comes_back_at_the_first_refusal_after_8_hours()
    {
        Refuse(3);
        _log.ClearFromLegacyList(Tenant);
        _log.GetLegacyListed(Tenant).Should().BeNull();
        _log.GetOpen(Tenant).Should().NotBeNull();

        _clock.Advance(TimeSpan.FromHours(7.9));
        Refuse();
        _clock.Advance(TimeSpan.FromHours(0.2));
        _log.GetLegacyListed(Tenant).Should().BeNull();

        Refuse();
        _log.GetLegacyListed(Tenant)!.Count.Should().Be(5);
    }

    [Fact]
    public void Clearing_a_list_with_no_notice_hides_nothing_later()
    {
        Refuse(2);
        _log.ClearFromLegacyList(Tenant);
        Refuse();

        _log.GetLegacyListed(Tenant).Should().NotBeNull();
    }
}
