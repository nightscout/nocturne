using System.Text.Json;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.Notifications;

/// <summary>Which v2 alarms still sound, for a bridge that had no connection when they were raised.</summary>
[Trait("Category", "Unit")]
public class OverlayAlarmStateTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private readonly OverlayAlarmState _state = new();

    private NotificationBase Raise(string title, int level = 1, string group = "default")
    {
        var alarm = new NotificationBase { Title = title, Level = level, Group = group };
        _state.Raised(Tenant, alarm);
        return alarm;
    }

    private void Clear(int level = 0, string group = "default") =>
        _state.Cleared(Tenant, new NotificationBase { Clear = true, Level = level, Group = group });

    private IEnumerable<string> Sounding => _state.Current(Tenant).Sounding.Select(alarm => alarm.Title);

    [Fact]
    public void The_most_severe_alarm_comes_last_so_that_it_is_the_one_on_screen()
    {
        Raise("urgent", level: 2, group: "a");
        Raise("first", group: "b");
        Raise("second", group: "c");

        Sounding.Should().Equal("first", "second", "urgent");
    }

    [Fact]
    public void An_alarm_raised_again_takes_the_place_of_the_earlier_one_under_an_id_of_its_own()
    {
        var first = Raise("high");
        var again = Raise("still high");

        Sounding.Should().Equal("still high");
        first.RaiseId.Should().NotBeNull();
        again.RaiseId.Should().NotBeNull();
        (again.RaiseId == first.RaiseId).Should().BeFalse();
    }

    [Fact]
    public void The_id_is_the_servers_whatever_the_caller_sent()
    {
        var sent = Guid.NewGuid();
        var alarm = new NotificationBase { Level = 1, RaiseId = sent };

        _state.Raised(Tenant, alarm);

        (alarm.RaiseId == sent).Should().BeFalse();
    }

    [Fact]
    public void Only_a_raised_alarm_has_an_id_on_the_wire()
    {
        JsonSerializer.Serialize(new NotificationBase(), JsonSerializerOptions.Web).Should().NotContain("raiseId");
        JsonSerializer.Serialize(Raise("high"), JsonSerializerOptions.Web).Should().Contain("raiseId");
    }

    [Theory]
    [InlineData(0, "default", new[] { "other" })]
    [InlineData(2, "default", new[] { "other" })]
    [InlineData(1, "default", new[] { "other", "urgent" })]
    [InlineData(2, "other", new[] { "warning", "urgent" })]
    [InlineData(2, "unknown", new[] { "warning", "other", "urgent" })]
    public void An_all_clear_ends_the_alarms_of_its_group_up_to_its_level(int level, string group, string[] left)
    {
        Raise("warning");
        Raise("urgent", level: 2);
        Raise("other", group: "other");

        Clear(level, group);

        Sounding.Should().Equal(left);
        _state.Current(Tenant).Cleared.Should().BeTrue("a client that hears it dismisses every alarm");
    }

    [Fact]
    public void A_tenant_at_its_cap_gives_up_the_oldest_alarm()
    {
        for (var i = 0; i <= OverlayAlarmState.MaxSoundingPerTenant; i++)
            Raise($"{i}", group: $"{i}");

        Sounding.Should().HaveCount(OverlayAlarmState.MaxSoundingPerTenant).And.NotContain("0");
    }

    [Fact]
    public void Tenants_do_not_share_alarms()
    {
        Raise("high");
        _state.Cleared(Guid.NewGuid(), new NotificationBase { Clear = true });

        Sounding.Should().Equal("high");
        _state.Current(Guid.NewGuid()).Sounding.Should().BeEmpty();
    }

    [Fact]
    public void What_is_kept_of_an_alarm_is_all_a_client_shows_and_bounded()
    {
        var alarm = new NotificationBase
        {
            Level = 2,
            Title = "Urgent low",
            Message = new string('x', 1_000_000),
            Group = "loop",
            Timestamp = 5,
            Plugin = "script",
            EventName = "low",
            Persistent = true,
            Count = 3,
            LastRecorded = 4,
            Debug = new string('x', 1_000_000),
        };

        _state.Raised(Tenant, alarm);

        var kept = _state.Current(Tenant).Sounding.Single();
        kept.Should().BeEquivalentTo(alarm, options => options.Excluding(a => a.Message).Excluding(a => a.Debug));
        kept.Message.Should().HaveLength(OverlayAlarmState.MaxTextLength);
        kept.Debug.Should().BeNull();
        alarm.Debug.Should().NotBeNull("clients that are connected hear the alarm as it was sent");
    }
}
