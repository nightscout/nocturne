using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class CanonicalGlucoseStreamTests
{
    // 12:00:00Z sits on a 5-minute boundary, so offsets within [0,5) share a bucket.
    private static readonly DateTime T0 = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    private static PatientDevice Cgm(int? rank = null, DateOnly? start = null, DateTime? created = null) => new()
    {
        Id = Guid.NewGuid(),
        DeviceCategory = DeviceCategory.CGM,
        Manufacturer = "Test",
        Model = "Test CGM",
        Rank = rank,
        StartDate = start,
        CreatedAt = created ?? T0.AddDays(-30),
    };

    private static SensorGlucose Reading(double minutes, Guid? deviceId = null, string? source = null, string? device = null, SensorGlucoseQuality? quality = null, double mgdl = 120) => new()
    {
        Id = Guid.NewGuid(),
        Mgdl = mgdl,
        Quality = quality,
        Timestamp = T0.AddMinutes(minutes),
        PatientDeviceId = deviceId,
        DataSource = source,
        Device = device,
    };

    [Fact]
    public void EmptyInput_ReturnsEmpty()
    {
        CanonicalGlucoseStream.Select([], []).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, null, "", "")]
    [InlineData("a|b", "c", "a", "b|c")]
    [InlineData("", "|", "|", "")]
    public void PseudoDeviceKeyAliases_ReturnInputUnchanged(
        string? firstSource, string? firstDevice, string? secondSource, string? secondDevice)
    {
        var readings = new[]
        {
            Reading(0, source: firstSource, device: firstDevice),
            Reading(1, source: secondSource, device: secondDevice),
        };

        CanonicalGlucoseStream.Select(readings, []).Should().BeSameAs(readings);
    }

    [Fact]
    public void PseudoDeviceSourceCase_RemainsDistinct()
    {
        var readings = new[] { Reading(0, source: "a"), Reading(1, source: "A") };

        CanonicalGlucoseStream.Select(readings, []).Should().ContainSingle().Which.Should().BeSameAs(readings[1]);
    }

    [Fact]
    public void RegisteredAndPseudoDeviceWithGuidSource_RemainDistinct()
    {
        var device = Cgm(rank: 1);
        var readings = new[] { Reading(0, device.Id), Reading(1, source: device.Id.ToString()) };

        CanonicalGlucoseStream.Select(readings, [device]).Should().ContainSingle().Which.Should().BeSameAs(readings[0]);
    }

    [Fact]
    public void SingleStream_ReturnsInputUnchanged()
    {
        var device = Cgm(rank: 1);
        var readings = new List<SensorGlucose> { Reading(0, device.Id), Reading(5, device.Id), Reading(10, device.Id) };

        var result = CanonicalGlucoseStream.Select(readings, [device]);

        result.Should().BeSameAs(readings);
    }

    [Fact]
    public void TwoDevices_HigherRankWinsEveryContestedBucket()
    {
        var primary = Cgm(rank: 1);
        var secondary = Cgm(rank: 2);
        var readings = new List<SensorGlucose>
        {
            Reading(0, primary.Id), Reading(1, secondary.Id),
            Reading(5, primary.Id), Reading(6, secondary.Id),
        };

        var result = CanonicalGlucoseStream.Select(readings, [primary, secondary]);

        result.Should().OnlyContain(r => r.PatientDeviceId == primary.Id);
        result.Should().HaveCount(2);
    }

    [Fact]
    public void SecondaryFillsBucketsThePrimaryMisses()
    {
        var primary = Cgm(rank: 1);
        var secondary = Cgm(rank: 2);
        var readings = new List<SensorGlucose>
        {
            Reading(0, primary.Id),
            Reading(6, secondary.Id),   // primary silent 12:05-12:10 → secondary fills
            Reading(10, primary.Id),
        };

        var result = CanonicalGlucoseStream.Select(readings, [primary, secondary]);

        result.Should().HaveCount(3);
        result[1].PatientDeviceId.Should().Be(secondary.Id);
    }

    [Fact]
    public void WinnersFullDensityIsKeptWithinTheBucket()
    {
        // 1-minute Libre-style primary vs 5-minute secondary: all five primary readings survive.
        var primary = Cgm(rank: 1);
        var secondary = Cgm(rank: 2);
        var readings = new List<SensorGlucose>
        {
            Reading(0, primary.Id), Reading(1, primary.Id), Reading(2, primary.Id),
            Reading(3, primary.Id), Reading(4, primary.Id),
            Reading(2.5, secondary.Id),
        };

        var result = CanonicalGlucoseStream.Select(readings, [primary, secondary]);

        result.Should().HaveCount(5);
        result.Should().OnlyContain(r => r.PatientDeviceId == primary.Id);
    }

    [Fact]
    public void UnrankedDevices_MostRecentStartDateWins()
    {
        var older = Cgm(start: new DateOnly(2026, 1, 1));
        var newer = Cgm(start: new DateOnly(2026, 6, 1));
        var readings = new List<SensorGlucose> { Reading(0, older.Id), Reading(1, newer.Id) };

        var result = CanonicalGlucoseStream.Select(readings, [older, newer]);

        result.Should().ContainSingle().Which.PatientDeviceId.Should().Be(newer.Id);
    }

    [Fact]
    public void RankedDeviceBeatsUnranked_RegardlessOfStartDate()
    {
        var ranked = Cgm(rank: 5, start: new DateOnly(2026, 1, 1));
        var unranked = Cgm(start: new DateOnly(2026, 6, 1));
        var readings = new List<SensorGlucose> { Reading(0, ranked.Id), Reading(1, unranked.Id) };

        var result = CanonicalGlucoseStream.Select(readings, [ranked, unranked]);

        result.Should().ContainSingle().Which.PatientDeviceId.Should().Be(ranked.Id);
    }

    [Fact]
    public void RegisteredDeviceBeatsPseudoDevice()
    {
        var device = Cgm(rank: 1);
        var readings = new List<SensorGlucose>
        {
            Reading(0, device.Id),
            Reading(1, source: "xdrip", device: "xDrip-DexcomG6"),
        };

        var result = CanonicalGlucoseStream.Select(readings, [device]);

        result.Should().ContainSingle().Which.PatientDeviceId.Should().Be(device.Id);
    }

    [Fact]
    public void PseudoDeviceFillsBucketsRegisteredDevicesMiss()
    {
        var device = Cgm(rank: 1);
        var readings = new List<SensorGlucose>
        {
            Reading(0, device.Id),
            Reading(6, source: "xdrip", device: "phone"),
        };

        var result = CanonicalGlucoseStream.Select(readings, [device]);

        result.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("glooko-connector")]
    [InlineData("nightscout-connector")]
    [InlineData("nocturne-remote-connector")]
    [InlineData("tidepool-connector")]
    public void ARelayPseudoDevice_LosesEveryBucketToTheDevicesOwnStream(string relay)
    {
        var readings = new List<SensorGlucose>
        {
            Reading(0, source: relay, device: "a-relayed-cgm"),
            Reading(1, source: "libre-connector", device: "linkup"),
            Reading(5, source: relay, device: "a-relayed-cgm"),
        };

        var result = CanonicalGlucoseStream.Select(readings, []);

        result.Should().HaveCount(2);
        result.Should().ContainSingle(r => r.DataSource == "libre-connector", "the device's own stream wins the bucket both reported");
        result.Should().ContainSingle(r => r.DataSource == relay, "the relay still fills a bucket the device missed");
    }

    [Theory]
    [InlineData("dexcom-connector")]
    [InlineData("xdrip")]
    public void TheTwiistPseudoDevice_LosesEveryBucketToTheCgmsOwnStream_WhicheverKeySortsFirst(string cgm)
    {
        var readings = new List<SensorGlucose>
        {
            Reading(0, source: DataSources.TwiistConnector, device: "relayed-cgm"),
            Reading(1, source: cgm, device: "own"),
            Reading(5, source: DataSources.TwiistConnector, device: "relayed-cgm"),
        };

        var result = CanonicalGlucoseStream.Select(readings, []);

        result.Should().HaveCount(2);
        result.Should().ContainSingle(r => r.DataSource == cgm);
        result.Should().ContainSingle(r => r.DataSource == DataSources.TwiistConnector);
    }

    [Fact]
    public void TwoPseudoDevices_StitchDeterministically_NotBlended()
    {
        var readings = new List<SensorGlucose>
        {
            Reading(0, source: "dexcom-connector", device: "share"),
            Reading(1, source: "libre-connector", device: "linkup"),
            Reading(5, source: "dexcom-connector", device: "share"),
            Reading(6, source: "libre-connector", device: "linkup"),
        };

        var result = CanonicalGlucoseStream.Select(readings, []);

        // Ordinal key order: dexcom-connector < libre-connector — same winner both buckets.
        result.Should().HaveCount(2);
        result.Should().OnlyContain(r => r.DataSource == "dexcom-connector");
    }

    [Theory]
    [InlineData(DataSources.DemoService)]
    [InlineData(DataSources.Testing)]
    public void AnEphemeralSource_CompetesOnlyWithItself(string ephemeral)
    {
        // "a-..." outranks "xdrip" by key, so in one shared pool the ephemeral stream would hide
        // the real reading a non-demo read is shown.
        var ephemeralReading = Reading(0, source: ephemeral, device: "a-sensor");
        var real = Reading(1, source: "xdrip", device: "phone");
        var otherEphemeral = Reading(2, source: ephemeral, device: "b-sensor");

        var result = CanonicalGlucoseStream.Select([ephemeralReading, real, otherEphemeral], []);

        result.Should().Equal(ephemeralReading, real);
    }

    [Fact]
    public void UnknownPatientDeviceId_TreatedAsPseudoDevice_BelowRegistered()
    {
        var registered = Cgm(rank: 1);
        var deleted = Guid.NewGuid();
        var readings = new List<SensorGlucose> { Reading(0, registered.Id), Reading(1, deleted) };

        var result = CanonicalGlucoseStream.Select(readings, [registered]);

        result.Should().ContainSingle().Which.PatientDeviceId.Should().Be(registered.Id);
    }

    [Fact]
    public void InputOrderIsPreserved()
    {
        var primary = Cgm(rank: 1);
        var secondary = Cgm(rank: 2);
        // Descending order, as v1 queries return.
        var readings = new List<SensorGlucose>
        {
            Reading(10, primary.Id), Reading(6, secondary.Id), Reading(0, primary.Id),
        };

        var result = CanonicalGlucoseStream.Select(readings, [primary, secondary]);

        result.Select(r => r.Timestamp).Should().BeInDescendingOrder();
        result.Should().HaveCount(3);
    }

    [Fact]
    public void BucketBoundary_SplitsAtAlignedFiveMinutes()
    {
        var primary = Cgm(rank: 1);
        var secondary = Cgm(rank: 2);
        var readings = new List<SensorGlucose>
        {
            Reading(4.5, secondary.Id),  // bucket [12:00,12:05): contested, primary wins below
            Reading(4.0, primary.Id),
            Reading(5.5, secondary.Id),  // bucket [12:05,12:10): secondary alone → kept
        };

        var result = CanonicalGlucoseStream.Select(readings, [primary, secondary]);

        result.Should().HaveCount(2);
        result.Select(r => r.PatientDeviceId).Should().Equal(primary.Id, secondary.Id);
    }

    [Fact]
    public void InvalidReadingOnly_LowerRankedUsableStreamWinsTheBucket()
    {
        var primary = Cgm(rank: 1);
        var secondary = Cgm(rank: 2);
        var invalid = Reading(1, primary.Id, quality: SensorGlucoseQuality.Invalid);
        var usable = Reading(2, secondary.Id);

        var result = CanonicalGlucoseStream.Select([invalid, usable], [primary, secondary]);

        result.Should().ContainSingle().Which.Should().BeSameAs(usable);
    }

    [Fact]
    public void ZeroValueReadingOnly_LowerRankedUsableStreamWinsTheBucket()
    {
        var primary = Cgm(rank: 1);
        var secondary = Cgm(rank: 2);
        var empty = Reading(1, primary.Id, mgdl: 0);
        var usable = Reading(2, secondary.Id);

        var result = CanonicalGlucoseStream.Select([empty, usable], [primary, secondary]);

        result.Should().ContainSingle().Which.Should().BeSameAs(usable);
    }

    [Fact]
    public void UncertainReading_CountsAsUsable()
    {
        var primary = Cgm(rank: 1);
        var secondary = Cgm(rank: 2);
        var uncertain = Reading(1, primary.Id, quality: SensorGlucoseQuality.Uncertain);
        var valid = Reading(2, secondary.Id, quality: SensorGlucoseQuality.Valid);

        var result = CanonicalGlucoseStream.Select([valid, uncertain], [primary, secondary]);

        result.Should().ContainSingle().Which.Should().BeSameAs(uncertain);
    }

    [Fact]
    public void NoUsableReadingInBucket_HigherRankedStreamStillWins()
    {
        var primary = Cgm(rank: 1);
        var secondary = Cgm(rank: 2);
        var first = Reading(1, primary.Id, quality: SensorGlucoseQuality.Invalid);
        var second = Reading(2, secondary.Id, quality: SensorGlucoseQuality.Invalid);

        var result = CanonicalGlucoseStream.Select([second, first], [primary, secondary]);

        result.Should().ContainSingle().Which.Should().BeSameAs(first);
    }

    [Fact]
    public void WinnerWithUsableAndInvalidReadings_KeepsBoth()
    {
        var primary = Cgm(rank: 1);
        var secondary = Cgm(rank: 2);
        var invalid = Reading(1, secondary.Id, quality: SensorGlucoseQuality.Invalid);
        var usable = Reading(2, secondary.Id);
        var other = Reading(3, primary.Id, quality: SensorGlucoseQuality.Invalid);

        var result = CanonicalGlucoseStream.Select([invalid, other, usable], [primary, secondary]);

        result.Should().Equal(invalid, usable);
    }

    [Fact]
    public void UsableStreamWins_OnlyInTheBucketWhereTheOtherIsInvalid()
    {
        var primary = Cgm(rank: 1);
        var secondary = Cgm(rank: 2);
        var readings = new List<SensorGlucose>
        {
            Reading(1, primary.Id, quality: SensorGlucoseQuality.Invalid), Reading(2, secondary.Id),
            Reading(6, primary.Id), Reading(7, secondary.Id),
        };

        var result = CanonicalGlucoseStream.Select(readings, [primary, secondary]);

        result.Select(r => r.PatientDeviceId).Should().Equal(secondary.Id, primary.Id);
    }
}
