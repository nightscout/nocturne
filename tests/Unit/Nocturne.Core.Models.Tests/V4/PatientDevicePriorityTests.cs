using System.Linq.Expressions;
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

    private static PatientDevicePriorityKeys<PatientDevice> NewKeys(Expression<Func<string, string>>? ordinalText = null) => new(
        d => d.Rank,
        d => d.StartDate,
        d => d.CreatedAt,
        d => d.SerialNumber,
        d => d.CatalogId,
        d => d.Model,
        d => d.Id,
        ordinalText);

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
    public void The_serial_number_breaks_a_tie_of_devices_created_together()
    {
        Wins(Cgm(serial: "a"), Cgm(serial: "b"));
    }

    [Fact]
    public void A_missing_serial_number_reads_as_an_empty_one()
    {
        Wins(Cgm(serial: null), Cgm(serial: "A"));
    }

    [Fact]
    public void A_missing_catalog_id_reads_as_an_empty_one()
    {
        Wins(Cgm(catalog: null), Cgm(catalog: "A"));
    }

    [Fact]
    public void The_catalog_id_breaks_a_tie_when_the_serials_tie()
    {
        Wins(Cgm(catalog: "a"), Cgm(catalog: "b"));
    }

    [Fact]
    public void The_model_breaks_a_tie_when_the_catalog_ids_tie()
    {
        Wins(Cgm(model: "G6"), Cgm(model: "G7"));
    }

    [Fact]
    public void Text_keys_compare_by_code_point_whatever_the_culture()
    {
        Wins(Cgm(serial: "B1"), Cgm(serial: "a"), alsoAsAQuery: false);
        Wins(Cgm(catalog: "K1"), Cgm(catalog: "k2"), alsoAsAQuery: false);
        Wins(Cgm(model: "M1"), Cgm(model: "m0"), alsoAsAQuery: false);
    }

    [Fact]
    public void A_text_key_is_wrapped_by_the_provider_s_ordinal_form_of_its_coalesced_value()
    {
        var keys = NewKeys(text => string.Concat(new[] { string.Empty }.Select(prefix => prefix + text.ToLowerInvariant())));
        var upper = Cgm(serial: "B1");
        var lower = Cgm(serial: "a");
        var missing = Cgm(serial: null);

        new[] { upper, lower, missing }.InPriorityOrder(keys).Should().Equal(missing, lower, upper);
        new[] { upper, lower, missing }.AsQueryable().InPriorityOrder(keys).Should().Equal(missing, lower, upper);
    }

    [Fact]
    public void A_sort_with_nothing_before_it_leads_in_its_own_direction()
    {
        int[] values = [2, 3, 1];

        new Sort<int, int>(v => v, descending: false, comparer: null).Apply(values, null).Should().Equal(1, 2, 3);
        new Sort<int, int>(v => v, descending: true, comparer: null).Apply(values, null).Should().Equal(3, 2, 1);
        new Sort<int, int>(v => v, descending: false, comparer: null).Apply(values.AsQueryable(), null).Should().Equal(1, 2, 3);
        new Sort<int, int>(v => v, descending: true, comparer: null).Apply(values.AsQueryable(), null).Should().Equal(3, 2, 1);
    }

    [Fact]
    public void The_snapshot_changes_with_each_key_an_edit_can_change_and_with_nothing_else()
    {
        var device = Cgm(rank: 1, start: new DateOnly(2026, 1, 1), serial: "s", catalog: "c", model: "m");
        var keys = NewKeys();
        var snapshot = keys.Snapshot(device);

        keys.Snapshot(device).Should().Equal(snapshot);
        keys.Snapshot(Cgm(id: Guid.NewGuid(), rank: 1, start: new DateOnly(2026, 1, 1), created: Created.AddDays(1), serial: "s", catalog: "c", model: "m"))
            .Should().Equal(snapshot, "the id and the creation time never change");
        keys.Snapshot(Cgm(rank: 2, start: new DateOnly(2026, 1, 1), serial: "s", catalog: "c", model: "m")).Should().NotEqual(snapshot);
        keys.Snapshot(Cgm(rank: 1, start: new DateOnly(2026, 1, 2), serial: "s", catalog: "c", model: "m")).Should().NotEqual(snapshot);
        keys.Snapshot(Cgm(rank: 1, start: new DateOnly(2026, 1, 1), serial: "t", catalog: "c", model: "m")).Should().NotEqual(snapshot);
        keys.Snapshot(Cgm(rank: 1, start: new DateOnly(2026, 1, 1), serial: "s", catalog: "d", model: "m")).Should().NotEqual(snapshot);
        keys.Snapshot(Cgm(rank: 1, start: new DateOnly(2026, 1, 1), serial: "s", catalog: "c", model: "n")).Should().NotEqual(snapshot);
    }

    [Fact]
    public void The_id_separates_rows_nothing_else_tells_apart()
    {
        Wins(Cgm(id: LowId), Cgm(id: HighId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_unranked_cgms_created_together_win_a_bucket_whatever_ids_they_were_given(bool primaryHasLowerId)
    {
        var primary = Cgm(id: primaryHasLowerId ? LowId : HighId, serial: "demo-cgm", model: "G7");
        var comparison = Cgm(id: primaryHasLowerId ? HighId : LowId, serial: "demo-cgm-secondary", model: "G6");
        var at = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        SensorGlucose[] readings =
        [
            new() { Id = Guid.NewGuid(), Timestamp = at, Mgdl = 110, PatientDeviceId = primary.Id },
            new() { Id = Guid.NewGuid(), Timestamp = at.AddMinutes(1), Mgdl = 111, PatientDeviceId = comparison.Id },
        ];

        CanonicalGlucoseStream.Select(readings, [comparison, primary])
            .Should().ContainSingle().Which.PatientDeviceId.Should().Be(primary.Id);
        new[] { comparison, primary }.InPriorityOrder().Should().Equal(primary, comparison);
    }
}
