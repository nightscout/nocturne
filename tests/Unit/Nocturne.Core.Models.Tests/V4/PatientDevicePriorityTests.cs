using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class PatientDevicePriorityTests
{
    private static readonly DateTime Created = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid LowId = Guid.Parse("00000000-0000-7000-8000-000000000001");
    private static readonly Guid HighId = Guid.Parse("00000000-0000-7000-8000-000000000002");

    private static PatientDevice Cgm(
        Guid? id = null, int? rank = null, DateOnly? start = null, DateTime? created = null,
        string? serial = null, string? catalog = null, string model = "Model") => new()
        {
            Id = id ?? Guid.NewGuid(),
            DeviceCategory = DeviceCategory.CGM,
            Rank = rank,
            StartDate = start,
            CreatedAt = created ?? Created,
            SerialNumber = serial,
            CatalogId = catalog,
            Model = model,
        };

    private static PatientDevicePriorityKeys<PatientDevice> NewKeys() => new(
        d => d.Rank,
        d => d.StartDate,
        d => d.CreatedAt,
        d => d.Id);

    private static void Wins(PatientDevice first, PatientDevice second, bool alsoAsAQuery = true)
    {
        new[] { first, second }.InPriorityOrder().Should().Equal(first, second);
        new[] { second, first }.InPriorityOrder().Should().Equal(first, second);

        var keys = NewKeys();
        new[] { second, first }.InPriorityOrder(keys).Should().Equal(first, second);
        if (alsoAsAQuery)
        {
            new[] { second, first }.AsQueryable().InPriorityOrder(keys).Should().Equal(first, second);
            new[] { first, second }.AsQueryable().InPriorityOrder(keys).Should().Equal(first, second);
        }
    }

    [Fact]
    public void A_ranked_device_leads_an_unranked_one()
    {
        Wins(Cgm(rank: 9), Cgm(start: new DateOnly(2026, 6, 1)));
    }

    [Fact]
    public void The_lower_rank_leads()
    {
        Wins(Cgm(rank: 1), Cgm(rank: 2));
    }

    [Fact]
    public void A_device_with_a_start_date_leads_one_without()
    {
        Wins(Cgm(start: new DateOnly(2000, 1, 1)), Cgm(start: null));
    }

    [Fact]
    public void The_newer_start_date_leads()
    {
        Wins(Cgm(start: new DateOnly(2026, 6, 2)), Cgm(start: new DateOnly(2026, 6, 1)));
    }

    [Fact]
    public void The_newer_record_leads_when_the_start_dates_tie()
    {
        Wins(Cgm(created: Created.AddSeconds(1)), Cgm(created: Created));
    }

    [Fact]
    public void A_sort_with_nothing_before_it_leads_in_its_own_direction()
    {
        int[] values = [2, 3, 1];

        new Sort<int, int>(v => v, descending: false).Apply(values, null).Should().Equal(1, 2, 3);
        new Sort<int, int>(v => v, descending: true).Apply(values, null).Should().Equal(3, 2, 1);
        new Sort<int, int>(v => v, descending: false).Apply(values.AsQueryable(), null).Should().Equal(1, 2, 3);
        new Sort<int, int>(v => v, descending: true).Apply(values.AsQueryable(), null).Should().Equal(3, 2, 1);
    }

    [Fact]
    public void The_snapshot_changes_with_each_key_an_edit_can_change_and_with_nothing_else()
    {
        var device = Cgm(rank: 1, start: new DateOnly(2026, 1, 1), serial: "s", catalog: "c", model: "m");
        var keys = NewKeys();
        var snapshot = keys.Snapshot(device);

        keys.Snapshot(device).Should().Equal(snapshot);
        keys.Snapshot(Cgm(id: Guid.NewGuid(), rank: 1, start: new DateOnly(2026, 1, 1), created: Created.AddDays(1), serial: "t", catalog: "d", model: "n"))
            .Should().Equal(snapshot, "the id and the creation time never change, and the serial, catalog id and model are not keys");
        keys.Snapshot(Cgm(rank: 2, start: new DateOnly(2026, 1, 1), serial: "s", catalog: "c", model: "m")).Should().NotEqual(snapshot);
        keys.Snapshot(Cgm(rank: 1, start: new DateOnly(2026, 1, 2), serial: "s", catalog: "c", model: "m")).Should().NotEqual(snapshot);
    }

    [Fact]
    public void The_id_separates_rows_nothing_else_tells_apart()
    {
        Wins(Cgm(id: LowId), Cgm(id: HighId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Of_two_unranked_cgms_saved_together_the_lower_id_wins_a_bucket_whatever_their_serials(bool primaryHasLowerId)
    {
        var start = new DateOnly(2026, 6, 15);
        var primary = Cgm(id: primaryHasLowerId ? LowId : HighId, start: start, serial: "demo-cgm", catalog: "dexcom-g7", model: "G7");
        var comparison = Cgm(id: primaryHasLowerId ? HighId : LowId, start: start, serial: "demo-cgm-secondary", catalog: "dexcom-g6", model: "G6");
        var winner = primaryHasLowerId ? primary : comparison;
        var at = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        SensorGlucose[] readings =
        [
            new() { Id = Guid.NewGuid(), Timestamp = at, Mgdl = 110, PatientDeviceId = primary.Id },
            new() { Id = Guid.NewGuid(), Timestamp = at.AddMinutes(1), Mgdl = 111, PatientDeviceId = comparison.Id },
        ];

        CanonicalGlucoseStream.Select(readings, [comparison, primary])
            .Should().ContainSingle().Which.PatientDeviceId.Should().Be(winner.Id);
        CanonicalGlucoseStream.Select(readings, [primary, comparison])
            .Should().ContainSingle().Which.PatientDeviceId.Should().Be(winner.Id);
        V041Order([comparison, primary]).First().Should().Be(winner);
    }

    /// <summary>
    /// Every order of a set of CGMs with ties on rank, start date and creation time is the order v0.4.1's
    /// stream gave them, so no tenant's chosen CGM changes on an upgrade from it.
    /// </summary>
    [Fact]
    public void Every_device_set_orders_as_v0_4_1_ordered_it()
    {
        var random = new Random(6176);
        int?[] ranks = [null, null, 0, 1];
        DateOnly?[] starts = [null, new DateOnly(2026, 1, 1), new DateOnly(2026, 2, 1)];
        DateTime[] created = [Created, Created, Created.AddMilliseconds(1)];
        string?[] texts = [null, "a", "B", "demo-cgm", "demo-cgm-secondary"];
        for (var set = 0; set < 2000; set++)
        {
            var devices = Enumerable.Range(0, random.Next(2, 6)).Select(_ => Cgm(
                id: Guid.CreateVersion7(Created),
                rank: ranks[random.Next(ranks.Length)],
                start: starts[random.Next(starts.Length)],
                created: created[random.Next(created.Length)],
                serial: texts[random.Next(texts.Length)],
                catalog: texts[random.Next(texts.Length)],
                model: texts[random.Next(texts.Length)] ?? "M")).ToList();

            var expected = V041Order(devices).ToList();
            devices.InPriorityOrder().Should().Equal(expected);
            devices.AsQueryable().InPriorityOrder(NewKeys()).Should().Equal(expected);
        }
    }

    /// <summary>The order v0.4.1's <c>CanonicalGlucoseStream.BuildPriorityMap</c> gave the CGMs, as it was written there.</summary>
    private static IEnumerable<PatientDevice> V041Order(IEnumerable<PatientDevice> devices) => devices
        .OrderBy(d => d.Rank == null)
        .ThenBy(d => d.Rank)
        .ThenByDescending(d => d.StartDate.HasValue)
        .ThenByDescending(d => d.StartDate)
        .ThenByDescending(d => d.CreatedAt)
        .ThenBy(d => d.Id);
}
