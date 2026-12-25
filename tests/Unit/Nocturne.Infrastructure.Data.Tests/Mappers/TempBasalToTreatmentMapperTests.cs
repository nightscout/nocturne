using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Tests.Mappers;

/// <summary>
/// Unit tests for TempBasalToTreatmentMapper
/// </summary>
[Trait("Category", "Unit")]
public class TempBasalToTreatmentMapperTests
{
    #region ToTreatment Tests

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_MapsBasicFields()
    {
        // Arrange
        var tempBasal = new TempBasal
        {
            Id = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"),
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000 + (30 * 60 * 1000)).UtcDateTime, // 30 minutes later
            Rate = 1.5,
            ScheduledRate = 0.8,
            Origin = TempBasalOrigin.Algorithm,
            App = "AAPS",
            Device = "openaps",
            DataSource = "openaps-connector",
            UtcOffset = -300,
            LegacyId = "legacy-basal-123",
            AdditionalProperties = new() { [UploadedAppFields.EnteredByKey] = "openaps" },
        };

        // Act
        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        // Assert
        result.Should().NotBeNull();
        result.EventType.Should().Be("Temp Basal");
        result.Mills.Should().Be(1700000000000);
        result.Duration.Should().BeApproximately(30.0, 0.001);
        result.Rate.Should().Be(1.5);
        result.Absolute.Should().Be(1.5);
        result.Temp.Should().Be("absolute");
        result.EnteredBy.Should().Be("openaps");
        result.AdditionalProperties!["app"].Should().Be("AAPS");
        result.DataSource.Should().Be("openaps-connector");
        result.UtcOffset.Should().Be(-300);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("legacy-basal-123", null)]
    [InlineData(null, "Trio")]
    public void ToTreatment_ServesAnEnteredByOnlyAsUploadedOrAsAV4ClientsApp(string? legacyId, string? enteredBy)
    {
        var tempBasal = CreateTempBasal(TempBasalOrigin.Algorithm, 1.2);
        tempBasal.LegacyId = legacyId;
        tempBasal.App = "Trio";
        tempBasal.Device = "Trio";

        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        result.EnteredBy.Should().Be(enteredBy);
        result.AdditionalProperties!["app"].Should().Be("Trio");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_ReportsServerClockNotEventTime()
    {
        var tempBasal = CreateTempBasal(TempBasalOrigin.Algorithm, 1.2);
        tempBasal.CreatedAt = tempBasal.StartTimestamp.AddDays(2);
        tempBasal.ModifiedAt = tempBasal.StartTimestamp.AddDays(3);

        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        result.SrvCreated.Should().Be(new DateTimeOffset(tempBasal.CreatedAt, TimeSpan.Zero).ToUnixTimeMilliseconds());
        result.SrvModified.Should().Be(new DateTimeOffset(tempBasal.ModifiedAt, TimeSpan.Zero).ToUnixTimeMilliseconds());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_SuspendedOrigin_RateIsZero()
    {
        // Arrange - suspended origin should always result in rate=0 regardless of Rate value
        var tempBasal = CreateTempBasal(TempBasalOrigin.Suspended, 1.5);

        // Act
        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        // Assert
        result.Should().NotBeNull();
        result.Rate.Should().Be(0);
        result.Absolute.Should().Be(0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_AlgorithmOrigin_PreservesRate()
    {
        // Arrange
        var tempBasal = CreateTempBasal(TempBasalOrigin.Algorithm, 1.2);

        // Act
        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        // Assert
        result.Should().NotBeNull();
        result.EventType.Should().Be("Temp Basal");
        result.Rate.Should().Be(1.2);
        result.Absolute.Should().Be(1.2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_ManualOrigin_PreservesRate()
    {
        // Arrange
        var tempBasal = CreateTempBasal(TempBasalOrigin.Manual, 2.0);

        // Act
        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        // Assert
        result.Should().NotBeNull();
        result.EventType.Should().Be("Temp Basal");
        result.Rate.Should().Be(2.0);
        result.Absolute.Should().Be(2.0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_CarriesOriginInAdditionalProperties()
    {
        // Arrange
        var tempBasal = CreateTempBasal(TempBasalOrigin.Algorithm, 1.0);

        // Act
        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        // Assert
        result.AdditionalProperties.Should().NotBeNull();
        result.AdditionalProperties!["basalOrigin"].Should().Be("Algorithm");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(TempBasalOrigin.Algorithm)]
    [InlineData(TempBasalOrigin.Manual)]
    [InlineData(TempBasalOrigin.Scheduled)]
    [InlineData(TempBasalOrigin.Suspended)]
    [InlineData(TempBasalOrigin.Inferred)]
    public void ToTreatment_WithoutAnUploadedFlag_LeavesAutomaticUnset(TempBasalOrigin origin)
    {
        var result = TempBasalToTreatmentMapper.ToTreatment(CreateTempBasal(origin, 1.0));

        result.Automatic.Should().BeNull();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(TempBasalOrigin.Manual, true)]
    [InlineData(TempBasalOrigin.Algorithm, false)]
    [InlineData(TempBasalOrigin.Suspended, true)]
    public void ToTreatment_ReturnsTheUploadedFlagAfterStorage(TempBasalOrigin origin, bool uploaded)
    {
        var tempBasal = CreateTempBasal(origin, 1.0);
        var stored = TempBasalAutomaticFlag.Keep(new Dictionary<string, object?> { ["id"] = "client-1" }, uploaded);
        tempBasal.AdditionalProperties = System.Text.Json.JsonSerializer
            .Deserialize<Dictionary<string, object?>>(System.Text.Json.JsonSerializer.Serialize(stored));

        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        result.Automatic.Should().Be(uploaded);
        result.AdditionalProperties.Should().NotContainKey(TempBasalAutomaticFlag.Field);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_CarriesScheduledRateInAdditionalProperties()
    {
        // Arrange
        var tempBasal = CreateTempBasal(TempBasalOrigin.Algorithm, 1.5);
        tempBasal.ScheduledRate = 0.8;

        // Act
        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        // Assert
        result.AdditionalProperties.Should().NotBeNull();
        result.AdditionalProperties!["scheduledRate"].Should().Be(0.8);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_NullScheduledRate_NotInAdditionalProperties()
    {
        // Arrange
        var tempBasal = CreateTempBasal(TempBasalOrigin.Algorithm, 1.0);
        tempBasal.ScheduledRate = null;

        // Act
        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        // Assert
        result.AdditionalProperties.Should().NotBeNull();
        result.AdditionalProperties!.Should().NotContainKey("scheduledRate");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_NullEndMills_DurationIsZero()
    {
        // Arrange
        var tempBasal = CreateTempBasal(TempBasalOrigin.Algorithm, 1.0);
        tempBasal.EndTimestamp = null;

        // Act
        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        // Assert
        result.Duration.Should().Be(0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_UsesLegacyIdWhenItIsAnObjectId()
    {
        // A caller-supplied 24-hex ObjectId round-trips via an exact LegacyId lookup, so it is
        // emitted verbatim.
        var tempBasal = CreateTempBasal(TempBasalOrigin.Algorithm, 1.0);
        tempBasal.LegacyId = "507f1f77bcf86cd799439011";

        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        result.Id.Should().Be("507f1f77bcf86cd799439011");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_FallsBackToGuidForNonObjectIdLegacyId()
    {
        // A non-ObjectId legacy string (e.g. a synthetic id) would serialize to an unresolvable
        // hash; emit the UUID instead so the wire ObjectId resolves via a uuid prefix range.
        var id = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
        var tempBasal = CreateTempBasal(TempBasalOrigin.Algorithm, 1.0);
        tempBasal.Id = id;
        tempBasal.LegacyId = "legacy-treatment-abc";

        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        result.Id.Should().Be(id.ToString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_UsesGuidWhenNoLegacyId()
    {
        // Arrange
        var id = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
        var tempBasal = CreateTempBasal(TempBasalOrigin.Algorithm, 1.0);
        tempBasal.Id = id;
        tempBasal.LegacyId = null;

        // Act
        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        // Assert
        result.Id.Should().Be(id.ToString());
    }

    #endregion

    #region ToTreatments Tests

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatments_BatchConversion()
    {
        // Arrange
        var tempBasals = new List<TempBasal>
        {
            CreateTempBasal(TempBasalOrigin.Algorithm, 1.0),
            CreateTempBasal(TempBasalOrigin.Suspended, 0.5),
            CreateTempBasal(TempBasalOrigin.Manual, 2.0),
        };
        tempBasals[0].StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime;
        tempBasals[1].StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700001000000).UtcDateTime;
        tempBasals[2].StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700002000000).UtcDateTime;

        // Act
        var result = TempBasalToTreatmentMapper.ToTreatments(tempBasals).ToList();

        // Assert
        result.Should().HaveCount(3);
        result.Should().AllSatisfy(t => t.EventType.Should().Be("Temp Basal"));

        // Algorithm origin preserves rate
        result[0].Rate.Should().Be(1.0);
        // Suspended origin forces rate to 0
        result[1].Rate.Should().Be(0);
        // Manual origin preserves rate
        result[2].Rate.Should().Be(2.0);
    }

    #endregion

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_CarriesClientIdAlongsideDisplayFields()
    {
        var tempBasal = CreateTempBasal(TempBasalOrigin.Algorithm, 1.2);
        tempBasal.AdditionalProperties = new() { ["id"] = "A1B2C3D4-0000-4000-8000-000000000001", ["other"] = "dropped" };

        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        result.AdditionalProperties.Should().ContainKey("id").WhoseValue.Should().Be("A1B2C3D4-0000-4000-8000-000000000001");
        result.AdditionalProperties.Should().ContainKey("basalOrigin");
        result.AdditionalProperties.Should().NotContainKey("other");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_RelativeTemp_ServesPercentAndRateButNoAbsolute()
    {
        var tempBasal = CreateTempBasal(TempBasalOrigin.Manual, 0.4);
        tempBasal.ScheduledRate = 0.8;
        tempBasal.Percent = -50;

        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        result.Percent.Should().Be(-50);
        result.Absolute.Should().BeNull("a Nightscout client takes absolute over percent");
        result.Rate.Should().Be(0.4);
        result.Temp.Should().BeNull();
        result.Duration.Should().BeApproximately(30.0, 0.001);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_RelativeTempWithRateFromSchedule_ServesOnlyPercent()
    {
        var tempBasal = CreateTempBasal(TempBasalOrigin.Manual, 0.4);
        tempBasal.ScheduledRate = 0.8;
        tempBasal.Percent = -50;
        tempBasal.RateFromSchedule = true;

        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        result.Percent.Should().Be(-50);
        result.Rate.Should().BeNull("the upload carried no rate");
        result.Absolute.Should().BeNull();
        result.DeliveredRate.Should().Be(0.4);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_RelativeTempOfUnknownRate_ServesOnlyPercent()
    {
        var tempBasal = CreateTempBasal(TempBasalOrigin.Manual, 0);
        tempBasal.Rate = null;
        tempBasal.Percent = -50;

        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        result.Percent.Should().Be(-50);
        result.Absolute.Should().BeNull();
        result.Rate.Should().BeNull();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0.4)]
    [InlineData(null)]
    public void ToTreatment_ReportedPercent_IsServedAsAnAbsoluteTempWithNoPercent(double? rate)
    {
        var tempBasal = CreateTempBasal(TempBasalOrigin.Manual, 0);
        tempBasal.Rate = rate;
        tempBasal.ReportedPercent = -50;

        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        result.Absolute.Should().Be(rate);
        result.Rate.Should().Be(rate);
        result.Percent.Should().BeNull();
        result.Temp.Should().Be("absolute");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_AbsoluteTemp_ServesNoPercent()
    {
        var result = TempBasalToTreatmentMapper.ToTreatment(CreateTempBasal(TempBasalOrigin.Manual, 1.4));

        result.Percent.Should().BeNull();
        result.Absolute.Should().Be(1.4);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ToTreatment_SuspendedRelativeTemp_ServesAbsoluteZero()
    {
        var tempBasal = CreateTempBasal(TempBasalOrigin.Suspended, 0.4);
        tempBasal.Percent = -50;

        var result = TempBasalToTreatmentMapper.ToTreatment(tempBasal);

        result.Absolute.Should().Be(0);
        result.Rate.Should().Be(0);
    }

    #region Helper Methods

    private static TempBasal CreateTempBasal(TempBasalOrigin origin, double rate)
    {
        return new TempBasal
        {
            Id = Guid.NewGuid(),
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1700001800000).UtcDateTime, // 30 minutes later
            Rate = rate,
            Origin = origin,
            App = "openaps",
            Device = "medtronic-pump",
            DataSource = "openaps-connector",
            UtcOffset = 0,
        };
    }

    #endregion
}
