using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class SiteWearTests
{
    private static readonly DateTime Day0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Pump = Guid.NewGuid();
    private static readonly Guid Cgm = Guid.NewGuid();
    private static readonly Guid OtherCgm = Guid.NewGuid();

    private static readonly TimeSpan Life = TimeSpan.FromDays(10) + TimeSpan.FromHours(12);

    private static DateTime At(double days, double hours = 0) => Day0.AddDays(days).AddHours(hours);

    private static WornSite Site(DateTime at, Guid? device, SiteWearEvent? source = null, DateTime? end = null, bool byUser = false, DateTime? runEnded = null, bool hasRun = false) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            PlacedAt = at,
            PatientDeviceId = device,
            DeviceEventId = source?.Id,
            RemovedAt = end,
            EndSetByUser = byUser,
            RunEndedAt = runEnded,
            HasRun = hasRun,
        };

    private static SiteWearEvent Event(DeviceEventType type, DateTime at, Guid? device) => new(Guid.CreateVersion7(), at, type, device);

    private static void Settle(IReadOnlyList<WornSite> sites, params SiteWearEvent[] events) =>
        SiteWear.Settle(
            sites, events.Reverse(), Day0.AddYears(-1),
            sites.Select(s => s.DeviceEventId).OfType<Guid>().ToHashSet(), _ => null,
            device => device == Cgm || device == OtherCgm ? Life : null);

    [Theory]
    [InlineData(DeviceEventType.SiteChange)]
    [InlineData(DeviceEventType.CannulaChange)]
    [InlineData(DeviceEventType.PodChange)]
    [InlineData(DeviceEventType.PodActivated)]
    [InlineData(DeviceEventType.PodDeactivated)]
    public void A_change_or_end_of_the_same_device_closes_what_was_worn(DeviceEventType type)
    {
        var first = Event(DeviceEventType.SiteChange, At(0), Pump);
        var site = Site(At(0), Pump, first);
        var next = Event(type, At(3), Pump);

        Settle([site], first, next);

        (site.RemovedAt, site.ClosedByDeviceEventId).Should().Be((At(3), next.Id));
    }

    [Fact]
    public void The_first_later_event_closes_it_and_the_ones_after_change_nothing()
    {
        var site = Site(At(0), Pump);
        Settle([site], Event(DeviceEventType.SiteChange, At(6), Pump), Event(DeviceEventType.SiteChange, At(3), Pump));

        site.DeviceEventId.Should().BeNull("three days are too many for the change to be about it");
        site.RemovedAt.Should().Be(At(3));
    }

    [Fact]
    public void An_end_that_was_worked_out_before_is_worked_out_again()
    {
        var site = Site(At(0), Pump, end: At(3));
        site.ClosedByDeviceEventId = Guid.NewGuid();

        Settle([site]);

        (site.RemovedAt, site.ClosedByDeviceEventId).Should().Be(((DateTime?)null, (Guid?)null));
    }

    [Fact]
    public void An_end_a_person_set_stays()
    {
        var site = Site(At(0), Pump, end: At(2), byUser: true);
        Settle([site], Event(DeviceEventType.SiteChange, At(1), Pump));
        site.RemovedAt.Should().Be(At(2));
    }

    [Fact]
    public void A_change_of_another_device_closes_nothing()
    {
        var site = Site(At(0), Cgm);
        Settle([site], Event(DeviceEventType.SensorChange, At(5), OtherCgm));
        site.RemovedAt.Should().BeNull();
    }

    [Fact]
    public void A_pre_soaked_sensor_is_taken_over_by_its_change_and_the_old_one_closes()
    {
        var old = Site(At(0), Cgm, Event(DeviceEventType.SensorChange, At(0), Cgm));
        var soaked = Site(At(9, 12), Cgm);
        var change = Event(DeviceEventType.SensorChange, At(10), Cgm);

        Settle([old, soaked], change, Event(DeviceEventType.SensorStart, At(10, 0.5), Cgm));

        (old.RemovedAt, old.ClosedByDeviceEventId).Should().Be((At(10), change.Id));
        (soaked.DeviceEventId, soaked.RemovedAt).Should().Be((change.Id, (DateTime?)null));
    }

    [Theory]
    [InlineData(48, true)]
    [InlineData(48.01, false)]
    public void A_change_takes_over_a_site_of_the_last_48_hours(double hours, bool taken)
    {
        var site = Site(At(0), Cgm);
        var change = Event(DeviceEventType.SensorChange, At(0, hours), Cgm);

        Settle([site], change);

        site.DeviceEventId.Should().Be(taken ? change.Id : null);
        site.RemovedAt.Should().Be(taken ? null : change.At);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void A_site_of_a_tracker_run_is_taken_over_only_by_a_record_of_the_change_it_started_with(double hours, bool taken)
    {
        var site = Site(At(0), Cgm, hasRun: true);
        var change = Event(DeviceEventType.SensorChange, At(0, hours), Cgm);

        Settle([site], change);

        (site.DeviceEventId, site.RemovedAt).Should().Be(taken ? (change.Id, (DateTime?)null) : ((Guid?)null, change.At));
    }

    [Fact]
    public void Of_two_sites_a_change_could_take_over_it_takes_the_newer_and_closes_the_other()
    {
        var older = Site(At(0), Cgm);
        var newer = Site(At(0, 5), Cgm);
        var change = Event(DeviceEventType.SensorChange, At(1), Cgm);

        Settle([older, newer], change);

        (older.RemovedAt, older.DeviceEventId).Should().Be((At(1), (Guid?)null));
        (newer.RemovedAt, newer.DeviceEventId).Should().Be(((DateTime?)null, change.Id));
    }

    [Fact]
    public void A_stop_just_before_the_change_ends_the_old_sensor_and_leaves_the_soaked_one()
    {
        var old = Site(At(0), Cgm, Event(DeviceEventType.SensorChange, At(0), Cgm));
        var soaked = Site(At(9, 12), Cgm);
        var stop = Event(DeviceEventType.SensorStop, At(10), Cgm);
        var again = Event(DeviceEventType.SensorStop, At(10, 0.05), Cgm);
        var change = Event(DeviceEventType.SensorChange, At(10, 0.1), Cgm);

        Settle([old, soaked], stop, again, change);

        (old.RemovedAt, old.ClosedByDeviceEventId).Should().Be((At(10), stop.Id));
        (soaked.DeviceEventId, soaked.RemovedAt).Should().Be((change.Id, (DateTime?)null));
    }

    [Theory]
    [InlineData(2, false, true)]
    [InlineData(2.01, false, false)]
    [InlineData(1, true, false)]
    public void A_change_soon_after_a_stop_takes_the_soaked_sensor_the_stop_ended(double hours, bool endedByUser, bool taken)
    {
        var soaked = endedByUser ? Site(At(9, 12), Cgm, end: At(10), byUser: true) : Site(At(9, 12), Cgm);
        var stop = Event(DeviceEventType.SensorStop, At(10), Cgm);
        var change = Event(DeviceEventType.SensorChange, At(10, hours), Cgm);

        Settle([soaked], Event(DeviceEventType.SensorChange, At(0), Cgm), stop, change);

        (soaked.DeviceEventId, soaked.RemovedAt).Should().Be(taken ? (change.Id, (DateTime?)null) : ((Guid?)null, At(10)));
        soaked.ClosedByDeviceEventId.Should().Be(taken || endedByUser ? null : stop.Id);
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(3, false, false)]
    [InlineData(1, true, false)]
    public void A_second_stop_leaves_the_soaked_sensor_that_only_a_start_follows(double hours, bool ofRun, bool open)
    {
        var old = Site(At(0), Cgm);
        var soaked = Site(At(9, 12), Cgm, hasRun: ofRun);
        var again = Event(DeviceEventType.SensorStop, At(10, hours), Cgm);

        Settle([old, soaked], Event(DeviceEventType.SensorStop, At(10), Cgm), again, Event(DeviceEventType.SensorStart, At(10, 3.5), Cgm));

        soaked.RemovedAt.Should().Be(open ? null : ofRun ? At(10) : again.At, "a site of a run is worn, and a late stop is about the sensor worn then");
    }

    [Theory]
    [InlineData(41, 41.0)]
    [InlineData(40, null)]
    [InlineData(20, null)]
    public void The_run_a_change_started_ends_the_site_it_takes_when_it_ended_after_the_change(double endedHours, double? endHours)
    {
        var older = Site(At(0), Pump);
        var site = Site(At(0, 5), Pump);
        var change = Event(DeviceEventType.SiteChange, At(0, 40), Pump);

        for (var i = 0; i < 2; i++)
            SiteWear.Settle([older, site], [change], At(-1), new HashSet<Guid>(), id => id == change.Id ? At(0, endedHours) : null, _ => null);

        (site.DeviceEventId, site.RemovedAt).Should().Be((change.Id, endHours is { } hours ? At(0, hours) : null));
        older.RemovedAt.Should().Be(change.At);
    }

    [Fact]
    public void Without_a_device_the_sensor_still_worn_is_taken_and_not_the_one_the_stop_ended()
    {
        var old = Site(At(0), null);
        var soaked = Site(At(0, 30), null);
        var change = Event(DeviceEventType.SensorChange, At(0, 41), null);

        Settle([old, soaked], Event(DeviceEventType.SensorStop, At(0, 40), null), change);

        (old.DeviceEventId, old.RemovedAt).Should().Be(((Guid?)null, At(0, 40)));
        (soaked.DeviceEventId, soaked.RemovedAt).Should().Be((change.Id, (DateTime?)null));
    }

    [Fact]
    public void A_sensor_of_a_run_that_was_stopped_is_not_the_next_one()
    {
        var failed = Site(At(0), Cgm, hasRun: true);
        Settle([failed], Event(DeviceEventType.SensorStop, At(0, 1), Cgm), Event(DeviceEventType.SensorChange, At(0, 1.5), Cgm));
        (failed.DeviceEventId, failed.RemovedAt).Should().Be(((Guid?)null, At(0, 1)));
    }

    [Fact]
    public void A_pod_that_was_deactivated_came_out_and_the_next_one_does_not_take_its_site()
    {
        var pod = Site(At(0), Pump);
        Settle([pod], Event(DeviceEventType.PodDeactivated, At(1, 20), Pump), Event(DeviceEventType.PodActivated, At(1, 20.1), Pump));
        (pod.DeviceEventId, pod.RemovedAt).Should().Be(((Guid?)null, At(1, 20)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_stop_ends_a_sensor_with_no_event_when_no_older_one_of_its_device_is_worn(bool otherDevice)
    {
        var site = Site(At(1), Cgm);
        var other = Site(At(0), OtherCgm);

        Settle(otherDevice ? [other, site] : [site], Event(DeviceEventType.SensorStop, At(2), Cgm));

        site.RemovedAt.Should().Be(At(2));
        other.RemovedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(2.01, false)]
    public void A_site_recorded_just_after_its_change_belongs_to_it_and_the_next_change_ends_it(double hours, bool taken)
    {
        var change = Event(DeviceEventType.SiteChange, At(0), Pump);
        var site = Site(At(0, hours), Pump);
        var next = Event(DeviceEventType.SiteChange, At(1, 12), Pump);

        Settle([site], change, next);

        (site.DeviceEventId, site.RemovedAt).Should().Be(taken ? (change.Id, next.At) : (next.Id, (DateTime?)null));
    }

    [Fact]
    public void A_site_recorded_after_a_second_change_belongs_to_that_one()
    {
        var failed = Event(DeviceEventType.SiteChange, At(0), Pump);
        var copy = Event(DeviceEventType.CannulaChange, At(0, 0.6), Pump);
        var second = Event(DeviceEventType.SiteChange, At(0, 0.5), Pump);
        var site = Site(At(0, 0.7), Pump);

        Settle([site], failed, second, copy);

        site.DeviceEventId.Should().Be(second.Id);
    }

    [Fact]
    public void Events_that_arrive_in_any_order_give_the_same_sites()
    {
        SiteWearEvent[] events =
        [
            Event(DeviceEventType.SiteChange, At(0, 1), Pump), Event(DeviceEventType.CannulaChange, At(0, 1.5), Pump),
            Event(DeviceEventType.SiteChange, At(1, 16), Pump), Event(DeviceEventType.PodDeactivated, At(3), Pump),
            Event(DeviceEventType.SiteChange, At(3, 0.2), Pump),
        ];
        DateTime[] placedAt = [At(0), At(0, 1.7), At(1, 17), At(2, 12)];
        var random = new Random(5);
        var answers = Enumerable.Range(0, 200).Select(_ =>
        {
            var sites = placedAt.Select((at, i) => new WornSite { Id = new Guid(i + 1, 0, 0, new byte[8]), PlacedAt = at, PatientDeviceId = Pump }).ToList();
            var known = new List<SiteWearEvent>();
            foreach (var e in events.OrderBy(_ => random.Next()))
            {
                known.Add(e);
                var from = e.At - SiteWear.SameChange;
                SiteWear.Settle(
                    [.. sites.Where(s => s.RemovedAt is null || s.RemovedAt >= from || s.PlacedAt >= from)],
                    known.Where(k => k.At >= from - SiteWear.LeadIn), from, sites.Select(s => s.DeviceEventId).OfType<Guid>().ToHashSet(), _ => null, _ => null);
            }

            return string.Join(";", sites.Select(s => $"{s.DeviceEventId} {s.RemovedAt:O} {s.ClosedByDeviceEventId}"));
        }).Distinct().ToList();

        answers.Should().ContainSingle();
    }

    [Fact]
    public void A_change_with_a_site_of_its_own_takes_none_over()
    {
        var change = Event(DeviceEventType.SensorChange, At(1), Cgm);
        var before = Site(At(0), Cgm);
        var own = Site(At(1), Cgm, change);

        Settle([before, own], change);

        (before.DeviceEventId, before.RemovedAt).Should().Be(((Guid?)null, At(1)));
        own.RemovedAt.Should().BeNull();
    }

    [Fact]
    public void Another_type_of_change_within_two_hours_is_the_same_change()
    {
        var first = Event(DeviceEventType.SiteChange, At(0), Pump);
        var site = Site(At(0), Pump, first);

        Settle([site], first, Event(DeviceEventType.CannulaChange, At(0, 2), Pump));

        site.RemovedAt.Should().BeNull();
    }

    [Fact]
    public void Another_type_of_change_after_two_hours_is_another_change()
    {
        var first = Event(DeviceEventType.SiteChange, At(0), Pump);
        var site = Site(At(0), Pump, first);

        Settle([site], first, Event(DeviceEventType.CannulaChange, At(0, 2.1), Pump));

        site.RemovedAt.Should().Be(At(0, 2.1));
    }

    [Fact]
    public void A_set_that_failed_is_replaced_within_the_two_hours()
    {
        var first = Event(DeviceEventType.SiteChange, At(0), Pump);
        var second = Event(DeviceEventType.SiteChange, At(0, 1), Pump);
        var failed = Site(At(0), Pump, first);
        var replacement = Site(At(0, 1), Pump, second);

        Settle(
            [failed, replacement], first, Event(DeviceEventType.CannulaChange, At(0, 0.1), Pump),
            second, Event(DeviceEventType.CannulaChange, At(0, 1.1), Pump));

        failed.RemovedAt.Should().Be(At(0, 1));
        replacement.RemovedAt.Should().BeNull();
    }

    [Fact]
    public void Changes_of_two_devices_within_two_hours_are_two_changes()
    {
        var one = Site(At(0), Cgm);
        var other = Site(At(0), OtherCgm);

        Settle([one, other], Event(DeviceEventType.SensorChange, At(5), Cgm), Event(DeviceEventType.TransmitterSensorInsert, At(5, 1), OtherCgm));

        (one.RemovedAt, other.RemovedAt).Should().Be((At(5), At(5, 1)));
    }

    [Fact]
    public void A_start_within_the_life_of_the_sensor_closes_nothing_and_one_past_it_does()
    {
        var site = Site(At(0), Cgm);
        Settle([site], Event(DeviceEventType.SensorStart, At(0, 1), Cgm), Event(DeviceEventType.SensorStart, At(10, 12), Cgm));
        site.RemovedAt.Should().BeNull();

        var next = Event(DeviceEventType.SensorStart, At(10, 13), Cgm);
        Settle([site], next);
        (site.RemovedAt, site.ClosedByDeviceEventId).Should().Be((At(10, 13), next.Id));
    }

    [Fact]
    public void A_start_closes_nothing_when_the_life_is_not_known()
    {
        var site = Site(At(0), null);
        Settle([site], Event(DeviceEventType.SensorStart, At(60), null));
        site.RemovedAt.Should().BeNull();
    }

    [Fact]
    public void A_start_tells_the_life_of_a_site_that_names_no_device()
    {
        var site = Site(At(0), null);
        Settle([site], Event(DeviceEventType.SensorStart, At(11), Cgm));
        site.RemovedAt.Should().Be(At(11));
    }

    [Fact]
    public void A_change_soon_after_the_start_that_placed_a_sensor_is_the_same_sensor_and_closes_the_one_before()
    {
        var old = Site(At(-10), Cgm, Event(DeviceEventType.SensorChange, At(-10), Cgm));
        var start = Event(DeviceEventType.SensorStart, At(0), Cgm);
        var site = Site(At(0), Cgm, start);

        Settle([old, site], start, Event(DeviceEventType.SensorChange, At(0, 0.5), Cgm));

        site.RemovedAt.Should().BeNull();
        old.RemovedAt.Should().Be(At(0, 0.5));
    }

    [Fact]
    public void Without_a_device_a_change_closes_the_only_one_worn()
    {
        var site = Site(At(0), Pump);
        Settle([site], Event(DeviceEventType.SiteChange, At(3), null));
        site.RemovedAt.Should().Be(At(3));
    }

    [Fact]
    public void Without_a_device_a_change_closes_neither_of_two()
    {
        var one = Site(At(0), Cgm);
        var other = Site(At(1), OtherCgm);

        Settle([one, other], Event(DeviceEventType.SensorChange, At(5), null));

        (one.RemovedAt, other.RemovedAt).Should().Be(((DateTime?)null, (DateTime?)null));
    }

    [Fact]
    public void A_run_a_person_ended_takes_its_site_out()
    {
        var site = Site(At(0), Cgm, runEnded: At(4));
        var other = Site(At(0), OtherCgm);

        Settle([site, other], Event(DeviceEventType.SensorChange, At(9), Cgm));

        (site.RemovedAt, site.ClosedByDeviceEventId).Should().Be((At(4), (Guid?)null));
        other.RemovedAt.Should().BeNull();
    }

    [Fact]
    public void A_run_that_ended_after_the_next_change_changes_nothing()
    {
        var site = Site(At(0), Cgm, runEnded: At(6));
        Settle([site], Event(DeviceEventType.SensorChange, At(5), Cgm));
        site.RemovedAt.Should().Be(At(5));
    }

    [Fact]
    public void The_stored_example_ends_when_the_next_set_went_in()
    {
        var first = Event(DeviceEventType.SiteChange, new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc), Pump);
        var second = Event(DeviceEventType.SiteChange, new(2026, 12, 22, 21, 0, 0, DateTimeKind.Utc), Pump);
        var one = Site(first.At, Pump, first);
        var two = Site(second.At, Pump, second);

        Settle([one, two], first, second);

        (one.RemovedAt, two.RemovedAt).Should().Be((second.At, (DateTime?)null));
    }

    [Fact]
    public void An_event_before_the_instant_to_settle_from_closes_nothing_but_still_names_its_change()
    {
        var first = Event(DeviceEventType.SiteChange, At(0), Pump);
        var second = Event(DeviceEventType.CannulaChange, At(0, 1), Pump);
        var site = Site(At(-3), Pump);

        SiteWear.Settle([site], [first, second], At(0, 0.5), new HashSet<Guid>(), _ => null, _ => null);

        site.RemovedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(DeviceEventType.SiteChange, SitePlacementKind.InfusionSite)]
    [InlineData(DeviceEventType.PodActivated, SitePlacementKind.InfusionSite)]
    [InlineData(DeviceEventType.SensorStart, SitePlacementKind.Sensor)]
    [InlineData(DeviceEventType.SensorChange, SitePlacementKind.Sensor)]
    [InlineData(DeviceEventType.SensorStop, null)]
    [InlineData(DeviceEventType.PodDeactivated, null)]
    [InlineData(DeviceEventType.ReservoirChange, null)]
    public void Only_an_event_that_puts_something_in_can_have_a_site(DeviceEventType type, SitePlacementKind? kind) =>
        SiteEvents.KindInsertedBy(type).Should().Be(kind);
}
