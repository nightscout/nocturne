using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests;

public class AlarmHubEventsTests
{
    [Theory]
    [InlineData(HubEvent.Alarm, false, false)]
    [InlineData(HubEvent.UrgentAlarm, true, false)]
    [InlineData(HubEvent.ClearAlarm, false, true)]
    [InlineData(HubEvent.EngineAlarm, false, false)]
    [InlineData(HubEvent.EngineUrgentAlarm, true, false)]
    [InlineData(HubEvent.EngineClearAlarm, false, true)]
    public void Each_event_maps_to_its_alarm_kind(HubEvent hubEvent, bool urgent, bool cleared)
    {
        AlarmHubEvents.Kinds.Should().ContainKey(hubEvent);
        AlarmHubEvents.Kinds[hubEvent].Should().Be(new AlarmEventKind(urgent, cleared));
    }

    [Fact]
    public void Only_the_six_alarm_events_are_listened_for()
    {
        AlarmHubEvents.Kinds.Should().HaveCount(6);
    }

    [Theory]
    [InlineData(HubEvent.Alarm, 1, false)]
    [InlineData(HubEvent.Alarm, 2, true)]
    [InlineData(HubEvent.Alarm, 3, true)]
    [InlineData(HubEvent.EngineAlarm, 1, false)]
    [InlineData(HubEvent.EngineAlarm, 2, true)]
    [InlineData(HubEvent.EngineUrgentAlarm, 1, true)]
    [InlineData(HubEvent.UrgentAlarm, 0, true)]
    [InlineData(HubEvent.EngineUrgentAlarm, 0, true)]
    public void An_alarm_is_urgent_by_its_event_or_by_its_level(HubEvent hubEvent, int level, bool urgent)
    {
        AlarmHubEvents.Kinds[hubEvent].IsUrgent(level).Should().Be(urgent);
    }
}
