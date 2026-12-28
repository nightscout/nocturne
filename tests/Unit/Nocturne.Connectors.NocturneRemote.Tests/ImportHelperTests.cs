using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Xunit;

namespace Nocturne.Connectors.NocturneRemote.Tests;

/// <summary>
/// An imported record arrives with the ids the remote instance gave it and its links. None names a row
/// of the local database, so a kept one fails the foreign key it is written into.
/// </summary>
public class ImportHelperTests
{
    private static readonly Guid RemoteId = Guid.CreateVersion7();
    private static readonly Guid RemotePatientDevice = Guid.CreateVersion7();
    private static readonly Guid RemoteDevice = Guid.CreateVersion7();

    [Fact]
    public void AnImportedBolusLosesTheDurationItsUploaderSent()
    {
        var bolus = new Bolus { Id = RemoteId, Insulin = 1, Duration = 7.75, AdditionalProperties = new() { ["duration"] = 7.75 } };

        ImportHelper.PrepareForImport([bolus], PatientLinks.None).Single().AdditionalProperties.Should().NotContainKey("duration");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnImportedNoteKeepsWholeMinutes(bool isAnnouncement)
    {
        var note = new Note { Id = RemoteId, IsAnnouncement = isAnnouncement, AdditionalProperties = new() { ["duration"] = 7.75 } };

        var prepared = ImportHelper.PrepareForImport([note], PatientLinks.None).Single();

        KeptField.Double(prepared.AdditionalProperties, "duration").Should().Be(8);
    }

    [Fact]
    public void ImportedCarbsKeepWholeMinutesAndTheExactLength()
    {
        var carbs = new CarbIntake
        {
            Id = RemoteId,
            Carbs = 30,
            AdditionalProperties = new() { ["duration"] = 119.75, [UploadedLength.ExactKey] = 7_185_000L },
        };

        var prepared = ImportHelper.PrepareForImport([carbs], PatientLinks.None).Single();

        KeptField.Double(prepared.AdditionalProperties, "duration").Should().Be(120);
        UploadedLength.ExactOf(prepared.AdditionalProperties).Should().Be(7_185_000);
    }

    [Fact]
    public void TheRemoteIdBecomesTheLegacyId()
    {
        var glucose = new SensorGlucose { Id = RemoteId, Mgdl = 120 };

        var prepared = ImportHelper.PrepareForImport([glucose], PatientLinks.None).Single();

        prepared.Id.Should().Be(Guid.Empty);
        prepared.LegacyId.Should().Be(RemoteId.ToString());
    }

    [Theory]
    [InlineData("nightscout-connector", 0.5, 3.0, null, 3.5, 3.0, 0.5)]
    [InlineData("nightscout-connector", 0.5, 3.0, 0.5, 3.5, 3.0, 0.5)]
    [InlineData(null, 0.5, null, null, null, null, 0.5)]
    [InlineData("mylife-connector", 4.0, null, null, null, 4.0, null)]
    [InlineData("tconnectsync-connector", 6.0, 2.5, null, null, 2.5, null)]
    [InlineData("nocturne-remote-connector", 5.0, null, null, null, null, null)]
    [InlineData("tconnectsync-connector", 3.14, 2.5, 0.64, 3.14, 2.5, 0.64)]
    [InlineData("mylife-connector", null, 4.0, null, null, 4.0, null)]
    public void ARecommendationARemoteStoredFromAnotherSourceIsReadByWhatThatSourceStored(
        string? source, double? stored, double? storedForCarbs, double? storedForCorrection,
        double? whole, double? forCarbs, double? forCorrection)
    {
        var prepared = Import("6a0000000000000000000001", source, stored, storedForCarbs, storedForCorrection);

        (prepared.InsulinRecommendation, prepared.InsulinRecommendationForCarbs, prepared.InsulinRecommendationForCorrection)
            .Should().Be((whole, forCarbs, forCorrection));
    }

    [Theory]
    [InlineData(null, 5.0, null, null)]
    [InlineData(null, 5.0, 4.0, 2.0)]
    [InlineData("01a2a9d3801f7adc8c3ebd37", 5.0, null, null)]
    [InlineData("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f", 5.0, null, null)]
    public void ARecommendationAClientGaveTheRemoteIsKeptAsItWasGiven(string? legacyId, double whole, double? forCarbs, double? forCorrection)
    {
        var prepared = Import(legacyId, source: null, whole, forCarbs, forCorrection);

        prepared.LegacyId.Should().Be(RemoteId.ToString());
        (prepared.InsulinRecommendation, prepared.InsulinRecommendationForCarbs, prepared.InsulinRecommendationForCorrection)
            .Should().Be((whole, forCarbs, forCorrection));
    }

    /// <summary>The remote pulled or imported it from a Nightscout that had it from a third instance, or copied it from one.</summary>
    [Theory]
    [InlineData("nightscout-connector", 3.5, 0.5)]
    [InlineData("nightscout-api-import", 3.5, 0.5)]
    [InlineData("mongodb-import", 3.5, 0.5)]
    [InlineData("nocturne-remote-connector", null, null)]
    public void ARecommendationUnderTheRowOfAThirdInstanceIsNoClients(string source, double? whole, double? forCorrection)
    {
        var prepared = Import("01a2a9d3801f7adc8c3ebd37", source, 0.5, 3, null);

        (prepared.InsulinRecommendation, prepared.InsulinRecommendationForCarbs, prepared.InsulinRecommendationForCorrection)
            .Should().Be((whole, 3.0, forCorrection));
    }

    private static BolusCalculation Import(
        string? legacyId, string? source, double? whole, double? forCarbs, double? forCorrection) =>
        ImportHelper.PrepareForImport([new BolusCalculation
        {
            Id = RemoteId, LegacyId = legacyId, DataSource = source, InsulinRecommendation = whole,
            InsulinRecommendationForCarbs = forCarbs, InsulinRecommendationForCorrection = forCorrection,
        }], PatientLinks.None).Single();

    [Fact]
    public void AGlucoseReadingLosesTheRemotePatientDevice()
    {
        var glucose = new SensorGlucose { Id = RemoteId, Mgdl = 120, PatientDeviceId = RemotePatientDevice };

        var prepared = ImportHelper.PrepareForImport([glucose], PatientLinks.None).Single();

        prepared.PatientDeviceId.Should().BeNull();
        prepared.Mgdl.Should().Be(120);
    }

    [Fact]
    public void ABolusLosesEveryRemoteLink()
    {
        var bolus = new Bolus
        {
            Id = RemoteId,
            Insulin = 2.5,
            PatientDeviceId = RemotePatientDevice,
            DeviceId = RemoteDevice,
            BolusCalculationId = Guid.CreateVersion7(),
            ApsSnapshotId = Guid.CreateVersion7(),
        };

        var prepared = ImportHelper.PrepareForImport([bolus], PatientLinks.None).Single();

        prepared.PatientDeviceId.Should().BeNull();
        prepared.DeviceId.Should().BeNull();
        prepared.BolusCalculationId.Should().BeNull();
        prepared.ApsSnapshotId.Should().BeNull();
        prepared.LegacyId.Should().Be(RemoteId.ToString());
        prepared.Insulin.Should().Be(2.5);
    }

    /// <summary>
    /// The context's patient insulin id names the remote's patient insulin. An empty one is what the
    /// publisher resolves to a local patient insulin, and an edit of the bolus reads that one back.
    /// </summary>
    [Fact]
    public void ABolusKeepsItsInsulinButNotTheRemotePatientInsulin()
    {
        var bolus = new Bolus
        {
            Id = RemoteId,
            Insulin = 2.5,
            InsulinContext = new TreatmentInsulinContext
            {
                PatientInsulinId = Guid.CreateVersion7(),
                InsulinName = "Fiasp",
                Dia = 4.5,
                Peak = 55,
                Curve = "ultra-rapid",
                Concentration = 100,
            },
        };

        var prepared = ImportHelper.PrepareForImport([bolus], PatientLinks.None).Single();

        prepared.InsulinContext.Should().BeEquivalentTo(new TreatmentInsulinContext
        {
            PatientInsulinId = Guid.Empty,
            InsulinName = "Fiasp",
            Dia = 4.5,
            Peak = 55,
            Curve = "ultra-rapid",
            Concentration = 100,
        });
    }

    [Fact]
    public void ABolusWithNoInsulinContextGetsNone()
    {
        var prepared = ImportHelper.PrepareForImport([new Bolus { Id = RemoteId, Insulin = 1 }], PatientLinks.None).Single();

        prepared.InsulinContext.Should().BeNull();
    }

    [Fact]
    public void ABasalInjectionKeepsItsInsulinButNotTheRemotePatientInsulin()
    {
        var injection = new BasalInjection { Id = RemoteId, Units = 20, InsulinContext = RemoteInsulin("Tresiba") };

        var prepared = ImportHelper.PrepareForImport([injection], PatientLinks.None).Single();

        prepared.InsulinContext.Should().BeEquivalentTo(RemoteInsulin("Tresiba") with { PatientInsulinId = Guid.Empty });
    }

    [Fact]
    public void ATempBasalKeepsItsInsulinButNotTheRemotePatientInsulin()
    {
        var tempBasal = new TempBasal { Id = RemoteId, InsulinContext = RemoteInsulin("Fiasp") };

        var prepared = ImportHelper.PrepareForImport([tempBasal], PatientLinks.None).Single();

        prepared.InsulinContext.Should().BeEquivalentTo(RemoteInsulin("Fiasp") with { PatientInsulinId = Guid.Empty });
    }

    private static TempBasal RemoteTempBasalUploadedWithFraction() => new()
    {
        Id = RemoteId,
        StartTimestamp = DateTime.UnixEpoch.AddMilliseconds(1_700_000_000_000),
        EndTimestamp = DateTime.UnixEpoch.AddMilliseconds(1_700_000_000_000 + 1_770_000),
        Rate = 0.5,
        AdditionalProperties = new() { [StateSpanMetadataExtensions.UploadedDurationKey] = 29.5 },
    };

    private static double? ServedDuration(TempBasal stored) =>
        JsonDocument.Parse(JsonSerializer.Serialize(TempBasalToTreatmentMapper.ToTreatment(stored)))
            .RootElement.GetProperty("duration").GetDouble();

    [Fact]
    public void ATempBasalCopiedAsItIsServesTheFractionItsUploaderSent()
    {
        ServedDuration(RemoteTempBasalUploadedWithFraction()).Should().Be(29.5);
    }

    [Fact]
    public void AnImportedTempBasalLosesTheDurationItsUploaderSentAndServesWhole()
    {
        var prepared = ImportHelper.PrepareForImport([RemoteTempBasalUploadedWithFraction()], PatientLinks.None).Single();

        prepared.AdditionalProperties.Should().NotContainKey(StateSpanMetadataExtensions.UploadedDurationKey);
        ServedDuration(prepared).Should().Be(30);
    }

    [Fact]
    public void AnImportedTempBasalKeepsTheOtherFieldsItsUploaderSent()
    {
        var tempBasal = RemoteTempBasalUploadedWithFraction();
        tempBasal.AdditionalProperties!["reason"] = "suspend";

        ImportHelper.PrepareForImport([tempBasal], PatientLinks.None).Single().AdditionalProperties
            .Should().ContainKey("reason").And.NotContainKey(StateSpanMetadataExtensions.UploadedDurationKey);
    }

    [Fact]
    public void ARecordWithNoInsulinContextGetsNone()
    {
        ImportHelper.PrepareForImport([new BasalInjection { Id = RemoteId }], PatientLinks.None).Single().InsulinContext.Should().BeNull();
        ImportHelper.PrepareForImport([new TempBasal { Id = RemoteId }], PatientLinks.None).Single().InsulinContext.Should().BeNull();
    }

    private static TreatmentInsulinContext RemoteInsulin(string name) => new()
    {
        PatientInsulinId = Guid.CreateVersion7(),
        InsulinName = name,
        Dia = 4.5,
        Peak = 55,
        Curve = null,
        Concentration = 100,
    };

    [Fact]
    public void ADeviceEventLosesTheRemoteDevices()
    {
        var deviceEvent = new DeviceEvent
        {
            Id = RemoteId,
            PatientDeviceId = RemotePatientDevice,
            DeviceId = RemoteDevice,
        };

        var prepared = ImportHelper.PrepareForImport([deviceEvent], PatientLinks.None).Single();

        prepared.PatientDeviceId.Should().BeNull();
        prepared.DeviceId.Should().BeNull();
        prepared.LegacyId.Should().Be(RemoteId.ToString());
    }

    [Fact]
    public void ARecordWithNoDeviceLinkKeepsItsFields()
    {
        var carbs = new CarbIntake { Id = RemoteId, Carbs = 30 };

        var prepared = ImportHelper.PrepareForImport([carbs], PatientLinks.None).Single();

        prepared.Carbs.Should().Be(30);
        prepared.LegacyId.Should().Be(RemoteId.ToString());
    }

    [Fact]
    public void AStateSpanIsKeyedUnderTheConnectorsPrefixAndItsRemoteOriginalId()
    {
        var span = new StateSpan { Id = RemoteId.ToString(), OriginalId = "tandem_usermode_1300", Category = StateSpanCategory.Exercise };

        var prepared = ImportHelper.PrepareStateSpansForImport([span]).Single();

        prepared.OriginalId.Should().Be("nocturneremote_tandem_usermode_1300");
        prepared.Id.Should().BeNull();
    }

    [Theory]
    [InlineData(240, true)]
    [InlineData(241, false)]
    public void AStateSpanAndItsActivityTakeThePrefixOnlyWhenTheKeyFitsTheOriginalIdColumn(int length, bool prefixed)
    {
        var id = "tandem_long_" + new string('a', length - "tandem_long_".Length);
        var expected = prefixed ? "nocturneremote_" + id : id;
        var span = new StateSpan { Id = RemoteId.ToString(), OriginalId = id, Category = StateSpanCategory.Exercise };
        var activity = new Activity { Id = id, Type = "Exercise" };

        ImportHelper.PrepareStateSpansForImport([span]).Single().OriginalId.Should().Be(expected);
        ImportHelper.PrepareActivitiesForImport([activity]).Single().Id.Should().Be(expected);
    }

    [Fact]
    public void AStateSpanWithNoOriginalIdIsKeyedByItsRemoteRowIdInItsStoredCase()
    {
        var span = new StateSpan { Id = RemoteId.ToString().ToUpperInvariant(), Category = StateSpanCategory.PumpMode };

        var prepared = ImportHelper.PrepareStateSpansForImport([span]).Single();

        prepared.OriginalId.Should().Be($"nocturneremote_{RemoteId}");
    }

    [Fact]
    public void AProfileSpanKeepsTheIdItsActivationIsKeyedBy()
    {
        var span = new StateSpan { Id = RemoteId.ToString(), OriginalId = "aaps_profile_1", Category = StateSpanCategory.Profile };

        var prepared = ImportHelper.PrepareStateSpansForImport([span]).Single();

        prepared.OriginalId.Should().Be("aaps_profile_1");
        prepared.Id.Should().Be(RemoteId.ToString());
    }

    [Theory]
    [InlineData(StateSpanCategory.Exercise, "Exercise", "tandem_usermode_1300")]
    [InlineData(StateSpanCategory.Illness, "Sick", "tandem_usermode_1301")]
    [InlineData(StateSpanCategory.Travel, "Travel", "0196A0B2-7C3D-7E4F-8A9B-0C1D2E3F4A5B")]
    [InlineData(StateSpanCategory.Motion, "walking", null)]
    public void AnActivityStoredAsASpanTakesTheKeyTheStateSpanCrawlGivesTheSpanItWasProjectedFrom(
        StateSpanCategory category, string state, string? originalId)
    {
        var remote = new StateSpan
        {
            Id = RemoteId.ToString(),
            OriginalId = originalId,
            Category = category,
            State = state,
            StartTimestamp = new DateTime(2026, 6, 10, 10, 0, 0, DateTimeKind.Utc),
        };
        var asActivity = ActivityStateSpanMapper.ToActivity(remote)!;

        var activity = ImportHelper.PrepareActivitiesForImport([asActivity]).Single();
        var span = ImportHelper.PrepareStateSpansForImport([remote]).Single();

        activity.Id.Should().StartWith("nocturneremote_").And.Be(span.OriginalId);
    }

    [Fact]
    public void AnActivityStoredAsASpanIsKeyedAsTheRekeyMigrationKeysTheRowAnEarlierCrawlStored()
    {
        var activity = new Activity { Id = "0196A0B2-7C3D-7E4F-8A9B-0C1D2E3F4A5B", Type = "Exercise" };

        ImportHelper.PrepareActivitiesForImport([activity]).Single().Id
            .Should().Be("nocturneremote_0196a0b2-7c3d-7e4f-8a9b-0c1d2e3f4a5b");
    }

    [Theory]
    [InlineData("heart rate", "bpm")]
    [InlineData("steps", "metric")]
    [InlineData("sleep", null)]
    public void AnActivityStoredOutsideTheStateSpansKeepsTheRemotesId(string type, string? property)
    {
        var activity = new Activity
        {
            Id = "remote-activity-1",
            Type = type,
            AdditionalProperties = property is null ? null : new Dictionary<string, object> { [property] = 1 },
        };

        ImportHelper.PrepareActivitiesForImport([activity]).Single().Id.Should().Be("remote-activity-1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AnActivityWithNoIdIsLeftWithout(string? id)
    {
        ImportHelper.PrepareActivitiesForImport([new Activity { Id = id, Type = "Exercise" }]).Single().Id.Should().Be(id);
    }
}
