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

    private static void Wins(PatientDevice first, PatientDevice second)
    {
        new[] { first, second }.InPriorityOrder().Should().Equal(first, second);
        new[] { second, first }.InPriorityOrder().Should().Equal(first, second);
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
