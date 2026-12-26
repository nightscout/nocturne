using FluentAssertions;
using Nocturne.Connectors.CareLink.Mappers;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Mappers;

public class CareLinkTreatmentMapperTests
{
    // pumpOffset 0 → marker dateTime is already UTC, keeping the arithmetic obvious.
    private const double NoOffset = 0;

    private static CareLinkData Data(params CareLinkMarker[] markers) =>
        new() { MedicalDeviceFamily = "780G", Markers = markers.ToList() };

    [Fact]
    public void MapBoluses_MapsInsulinMarker_WithTotalAmountsAndDevice()
    {
        var data = Data(new CareLinkMarker
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            Id = 120,
            BolusType = "FAST",
            ActivationType = "MANUAL",
            ProgrammedFastAmount = 0.8,
            DeliveredFastAmount = 0.7,
            ProgrammedExtendedAmount = 0.2,
            DeliveredExtendedAmount = 0.1,
            Index = 0,
        });

        var boluses = CareLinkTreatmentMapper.MapBoluses(data, NoOffset);

        boluses.Should().HaveCount(1);
        var bolus = boluses[0];
        bolus.Programmed.Should().Be(1.0);
        bolus.Delivered.Should().BeApproximately(0.8, 1e-9);
        bolus.Insulin.Should().BeApproximately(0.8, 1e-9);
        bolus.BolusType.Should().Be(BolusType.Normal);
        bolus.Automatic.Should().BeFalse();
        bolus.Kind.Should().Be(BolusKind.Manual);
        bolus.Duration.Should().BeNull();
        bolus.Device.Should().Be("CareLink 780G");
        bolus.Timestamp.Should().Be(new DateTime(2026, 6, 10, 11, 59, 25, DateTimeKind.Utc));
    }

    [Fact]
    public void MapBoluses_SetsAutomaticAndAlgorithmKind_ForAutocorrection()
    {
        var data = Data(new CareLinkMarker
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            Id = 1,
            BolusType = "FAST",
            ActivationType = "AUTOCORRECTION",
            ProgrammedFastAmount = 0.3,
            DeliveredFastAmount = 0.3,
        });

        var bolus = CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Single();

        bolus.Automatic.Should().BeTrue();
        bolus.Kind.Should().Be(BolusKind.Algorithm);
    }

    [Theory]
    [InlineData("SQUARE", BolusType.Square)]
    [InlineData("DUAL", BolusType.Dual)]
    public void MapBoluses_SetsDuration_OnlyForExtendedBolusTypes(string bolusType, BolusType expected)
    {
        var data = Data(new CareLinkMarker
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            Id = 5,
            BolusType = bolusType,
            ActivationType = "MANUAL",
            ProgrammedFastAmount = 1.0,
            DeliveredFastAmount = 1.0,
            ProgrammedExtendedAmount = 1.0,
            DeliveredExtendedAmount = 1.0,
            ProgrammedDuration = 120,
        });

        var bolus = CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Single();

        bolus.BolusType.Should().Be(expected);
        bolus.Duration.Should().Be(120);
    }

    [Theory]
    [InlineData("SQUARE")]
    [InlineData("DUAL")]
    public void MapBoluses_OneStoppedEarly_KeepsTheTimeItsExtendedPartRan(string bolusType)
    {
        var data = Data(new CareLinkMarker
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            Id = 5,
            BolusType = bolusType,
            ProgrammedFastAmount = 2.0,
            DeliveredFastAmount = 2.0,
            ProgrammedExtendedAmount = 4.0,
            DeliveredExtendedAmount = 1.0,
            ProgrammedDuration = 240,
        });

        CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Single().Duration.Should().Be(60);
    }

    [Theory]
    [InlineData("DUAL", 1.0, 2.0, 1.0)]
    [InlineData("DUAL", null, 2.0, null)]
    [InlineData("DUAL", 1.0, null, null)]
    [InlineData("SQUARE", 1.0, 2.0, null)]
    [InlineData("NORMAL", 1.0, 2.0, null)]
    public void MapBoluses_KeepsThePartGivenAtOnce_OnlyOfADualBolusThatReportsIt(
        string bolusType, double? fast, double? extended, double? expected)
    {
        var data = Data(new CareLinkMarker
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            Id = 5,
            BolusType = bolusType,
            DeliveredFastAmount = fast,
            DeliveredExtendedAmount = extended,
            ProgrammedDuration = 120,
        });

        CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Single().ImmediateInsulin.Should().Be(expected);
    }

    [Fact]
    public void MapBoluses_SkipsMarkers_WithNoProgrammedOrDeliveredInsulin()
    {
        var data = Data(new CareLinkMarker
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            Id = 9,
            ProgrammedFastAmount = 0,
            DeliveredFastAmount = 0,
        });

        CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Should().BeEmpty();
    }

    [Fact]
    public void MapBoluses_SkipsMarker_WithAProgrammedAmountAndNoDeliveredAmount()
    {
        var data = Data(new CareLinkMarker
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            Id = 9,
            ProgrammedFastAmount = 1.5,
        });

        CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Should().BeEmpty();
    }

    private static CareLinkData Bolus(string? bolusType, double? deliveredFast, double? deliveredExtended,
        double? programmedFast = null, double? programmedExtended = null) =>
        Data(new CareLinkMarker
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            Id = 9,
            BolusType = bolusType,
            ProgrammedFastAmount = programmedFast,
            ProgrammedExtendedAmount = programmedExtended,
            DeliveredFastAmount = deliveredFast,
            DeliveredExtendedAmount = deliveredExtended,
        });

    [Theory]
    [InlineData("NORMAL")]
    [InlineData("FAST")]
    [InlineData(null)]
    public void MapBoluses_SkipsANormalBolus_WithNoDeliveredFastAmount(string? bolusType)
    {
        var data = Bolus(bolusType, deliveredFast: null, deliveredExtended: 0, programmedFast: 1.5);

        CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Should().BeEmpty();
    }

    [Fact]
    public void MapBoluses_MapsANormalBolus_WithADeliveredFastAmountOfZero()
    {
        var data = Bolus("NORMAL", deliveredFast: 0, deliveredExtended: null, programmedFast: 1.5);

        CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Should().ContainSingle().Which.Delivered.Should().Be(0);
    }

    [Fact]
    public void MapBoluses_SkipsASquareBolus_WithNoDeliveredExtendedAmount()
    {
        var data = Bolus("SQUARE", deliveredFast: 0, deliveredExtended: null, programmedExtended: 2);

        CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Should().BeEmpty();
    }

    [Fact]
    public void MapBoluses_MapsASquareBolus_WithADeliveredExtendedAmount()
    {
        var data = Bolus("SQUARE", deliveredFast: null, deliveredExtended: 2, programmedExtended: 2);

        CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Should().ContainSingle().Which.Delivered.Should().Be(2);
    }

    [Fact]
    public void MapBoluses_SkipsADualBolus_WithBothDeliveredAmountsMissing()
    {
        var data = Bolus("DUAL", deliveredFast: null, deliveredExtended: null, programmedFast: 1, programmedExtended: 1);

        CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Should().BeEmpty();
    }

    [Theory]
    [InlineData(1.0, null, 1.0)]
    [InlineData(null, 1.5, 1.5)]
    public void MapBoluses_StoresTheKnownPartOfADualBolus_WhoseOtherDeliveredPartIsMissing(
        double? deliveredFast, double? deliveredExtended, double known)
    {
        var data = Bolus("DUAL", deliveredFast: deliveredFast, deliveredExtended: deliveredExtended,
            programmedFast: 1, programmedExtended: 1.5);

        var bolus = CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Should().ContainSingle().Subject;
        bolus.Delivered.Should().Be(known);
        bolus.Insulin.Should().Be(known);
        bolus.Programmed.Should().Be(2.5);
    }

    [Theory]
    [InlineData("NORMAL", null, null)]
    [InlineData("SQUARE", 0.0, null)]
    [InlineData("DUAL", null, null)]
    [InlineData("DUAL", 1.0, null)]
    [InlineData("DUAL", null, 1.5)]
    public void MapBoluses_LeavesTheProgrammedAmountUnknown_WhenAPartOfItIsMissing(
        string bolusType, double? programmedFast, double? programmedExtended)
    {
        var data = Bolus(bolusType, deliveredFast: 1, deliveredExtended: 1.5, programmedFast, programmedExtended);

        var bolus = CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Should().ContainSingle().Subject;
        bolus.Programmed.Should().BeNull();
        bolus.Delivered.Should().Be(2.5);
    }

    [Fact]
    public void MapBoluses_KeepsABolusStoppedAtZero_WhenOneProgrammedPartIsMissing()
    {
        var data = Bolus("DUAL", deliveredFast: 0, deliveredExtended: null, programmedFast: 1);

        var bolus = CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Should().ContainSingle().Subject;
        bolus.Delivered.Should().Be(0);
        bolus.Programmed.Should().BeNull();
    }

    [Fact]
    public void MapBoluses_SkipsMarker_WhoseDeliveredAmountIsZeroAndNothingWasProgrammed()
    {
        var data = Data(new CareLinkMarker
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            Id = 9,
            DeliveredFastAmount = 0,
        });

        CareLinkTreatmentMapper.MapBoluses(data, NoOffset).Should().BeEmpty();
    }

    [Fact]
    public void MapBoluses_StoresZeroDelivered_WhenAProgrammedBolusWasStoppedAtZero()
    {
        var data = Data(new CareLinkMarker
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            Id = 9,
            ProgrammedFastAmount = 1.5,
            DeliveredFastAmount = 0,
        });

        var boluses = CareLinkTreatmentMapper.MapBoluses(data, NoOffset);

        boluses.Should().ContainSingle().Which.Delivered.Should().Be(0);
    }

    [Fact]
    public void MapCarbIntakes_SkipsMealMarker_WithNoAmount()
    {
        var data = Data(new CareLinkMarker { Type = "MEAL", DateTime = "2026-06-10T12:19:35" });

        CareLinkTreatmentMapper.MapCarbIntakes(data, NoOffset).Should().BeEmpty();
    }

    [Fact]
    public void MapCarbIntakes_SkipsMealMarker_WithAnAmountOfZero()
    {
        var data = Data(new CareLinkMarker { Type = "MEAL", DateTime = "2026-06-10T12:19:35", Amount = 0 });

        CareLinkTreatmentMapper.MapCarbIntakes(data, NoOffset).Should().BeEmpty();
    }

    [Fact]
    public void MapTempBasals_SkipsMarker_WithNoBolusAmount()
    {
        var data = Data(
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:54:39", Id = 119 });

        CareLinkTreatmentMapper.MapTempBasals(data, NoOffset).Should().BeEmpty();
    }

    [Fact]
    public void MapTempBasals_MapsMarker_WithABolusAmountOfZero()
    {
        var data = Data(
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:54:39", Id = 119, BolusAmount = 0 });

        var basals = CareLinkTreatmentMapper.MapTempBasals(data, NoOffset);

        basals.Should().ContainSingle().Which.Rate.Should().Be(0);
    }

    [Fact]
    public void MapTempBasals_AMarkerWithNoAmountStillEndsThePreviousDeliveryAtItsStart()
    {
        var data = Data(
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:54:39", Id = 119, BolusAmount = 0.275 },
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:58:39", Id = 120 });

        var basals = CareLinkTreatmentMapper.MapTempBasals(data, NoOffset);

        var only = basals.Should().ContainSingle().Subject;
        only.EndTimestamp.Should().Be(new DateTime(2026, 6, 10, 11, 58, 39, DateTimeKind.Utc));
        only.Rate.Should().BeApproximately(0.275 * 60.0 / 4, 1e-6);
    }

    [Fact]
    public void MapCarbIntakes_MapsMealMarker()
    {
        var data = Data(new CareLinkMarker
        {
            Type = "MEAL",
            DateTime = "2026-06-10T12:19:35",
            Amount = 40,
            Index = 5,
        });

        var carbs = CareLinkTreatmentMapper.MapCarbIntakes(data, NoOffset);

        carbs.Should().HaveCount(1);
        carbs[0].Carbs.Should().Be(40);
        carbs[0].AbsorptionTime.Should().BeNull();
        carbs[0].Timestamp.Should().Be(new DateTime(2026, 6, 10, 12, 19, 35, DateTimeKind.Utc));
    }

    [Fact]
    public void MapTempBasals_ComputesHourlyRateAndAlgorithmOrigin()
    {
        // Two auto-basal markers 5 minutes apart: 0.275 U over 5 min → 3.3 U/hr.
        var data = Data(
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:54:39", Id = 119, BolusAmount = 0.275, Index = 0 },
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:59:39", Id = 120, BolusAmount = 0.1, Index = 1 });

        var basals = CareLinkTreatmentMapper.MapTempBasals(data, NoOffset);

        basals.Should().HaveCount(2);
        var first = basals[0];
        first.Origin.Should().Be(TempBasalOrigin.Algorithm);
        first.Rate.Should().BeApproximately(3.3, 1e-6);
        first.StartTimestamp.Should().Be(new DateTime(2026, 6, 10, 11, 54, 39, DateTimeKind.Utc));
        first.EndTimestamp.Should().Be(new DateTime(2026, 6, 10, 11, 59, 39, DateTimeKind.Utc));

        // Last micro-bolus has no following marker → bounded by the 5-minute fallback.
        basals[1].EndTimestamp.Should().Be(basals[1].StartTimestamp.AddMinutes(5));
    }

    /// <summary>
    /// A 780G that spent four and a half hours in manual mode stored its last automatic delivery
    /// before it as 275 minutes at 0.022 U/h, bridging the manual stretch, once the first delivery
    /// after it arrived.
    /// </summary>
    [Fact]
    public void MapTempBasals_AcrossAStretchWithNoAutomaticDelivery_KeepsEachDeliveryToItsOwnCycle()
    {
        var data = Data(
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-11-30T18:48:41", BolusAmount = 0.178571 },
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-11-30T18:53:35", BolusAmount = 0.1 },
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-11-30T23:28:35", BolusAmount = 0.075 });

        var basals = CareLinkTreatmentMapper.MapTempBasals(data, NoOffset);

        basals.Should().HaveCount(3);
        basals[0].EndTimestamp.Should().Be(basals[1].StartTimestamp, "the next delivery came within one cycle");
        basals[1].StartTimestamp.Should().Be(new DateTime(2026, 11, 30, 18, 53, 35, DateTimeKind.Utc));
        basals[1].EndTimestamp.Should().Be(basals[1].StartTimestamp.AddMinutes(5));
        basals[1].Rate.Should().BeApproximately(1.2, 1e-6);
        basals[2].StartTimestamp.Should().Be(new DateTime(2026, 11, 30, 23, 28, 35, DateTimeKind.Utc));
    }

    [Theory]
    [InlineData(6, 6)]
    [InlineData(7, 5)]
    [InlineData(10, 5)]
    public void MapTempBasals_EndsAtTheNextDeliveryOnlyWithinACycleAndAMinute(int minutesToNext, int expectedMinutes)
    {
        var data = Data(
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:00:00", BolusAmount = 0.3 },
            new CareLinkMarker
            {
                Type = "AUTO_BASAL_DELIVERY",
                DateTime = new DateTime(2026, 6, 10, 11, minutesToNext, 0).ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                BolusAmount = 0.1,
            });

        var first = CareLinkTreatmentMapper.MapTempBasals(data, NoOffset)[0];

        (first.EndTimestamp - first.StartTimestamp).Should().Be(TimeSpan.FromMinutes(expectedMinutes));
        first.Rate.Should().BeApproximately(0.3 * 60 / expectedMinutes, 1e-9);
    }

    private static CareLinkMarker AutoBasal(string time, double? amount, long? id = null) =>
        new() { Type = "AUTO_BASAL_DELIVERY", DateTime = time, Id = id, BolusAmount = amount };

    private static double Units(TempBasal basal) => basal.Rate!.Value * (basal.EndTimestamp!.Value - basal.StartTimestamp).TotalHours;

    [Theory]
    [InlineData("2026-06-10T11:00:01")]
    [InlineData("2026-06-10T11:00:30")]
    [InlineData("2026-06-10T11:01:00")]
    public void MapTempBasals_KeepsTheInsulinOfADelivery_HoweverCloseTheNextOneIs(string next)
    {
        var basals = CareLinkTreatmentMapper.MapTempBasals(
            Data(AutoBasal("2026-06-10T11:00:00", 0.3), AutoBasal(next, 0.1)), NoOffset);

        basals.Should().HaveCount(2);
        basals[0].EndTimestamp.Should().Be(basals[1].StartTimestamp, "a reader cuts a record that runs into the next one");
        Units(basals[0]).Should().BeApproximately(0.3, 1e-9);
        Units(basals[1]).Should().BeApproximately(0.1, 1e-9);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(119L, 120L)]
    public void MapTempBasals_AddsUpTheDeliveriesOfOneInstant(long? firstId, long? secondId)
    {
        var basal = CareLinkTreatmentMapper.MapTempBasals(
            Data(
                AutoBasal("2026-06-10T11:00:00", 0.3, firstId),
                AutoBasal("2026-06-10T11:00:00", null),
                AutoBasal("2026-06-10T11:00:00", 0.1, secondId)), NoOffset).Should().ContainSingle().Subject;

        (basal.EndTimestamp - basal.StartTimestamp).Should().Be(TimeSpan.FromMinutes(5));
        Units(basal).Should().BeApproximately(0.4, 1e-9);
    }

    [Fact]
    public void MapTempBasals_AddsUpEqualDeliveriesOfOneInstant_WhoseIdsDiffer()
    {
        var basal = CareLinkTreatmentMapper.MapTempBasals(
            Data(AutoBasal("2026-06-10T11:00:00", 0.1, 119), AutoBasal("2026-06-10T11:00:00", 0.1, 120)), NoOffset)
            .Should().ContainSingle().Subject;

        Units(basal).Should().BeApproximately(0.2, 1e-9);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(119L)]
    public void MapTempBasals_CountsADeliverySentTwiceOnce(long? id)
    {
        var basal = CareLinkTreatmentMapper.MapTempBasals(
            Data(AutoBasal("2026-06-10T11:00:00", 0.3, id), AutoBasal("2026-06-10T11:00:00", 0.3, id)), NoOffset)
            .Should().ContainSingle().Subject;

        Units(basal).Should().BeApproximately(0.3, 1e-9);
    }

    private static CareLinkMarker BolusWithNoId(
        string bolusType, double delivered, double? programmedFast = null, double? programmedExtended = null) => new()
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            BolusType = bolusType,
            ProgrammedFastAmount = programmedFast,
            ProgrammedExtendedAmount = programmedExtended,
            DeliveredFastAmount = bolusType is "SQUARE" ? null : bolusType is "DUAL" ? 0.5 : delivered,
            DeliveredExtendedAmount = bolusType is "FAST" ? null : delivered,
        };

    [Theory]
    [InlineData("SQUARE", null, 2.0)]
    [InlineData("SQUARE", null, null)]
    [InlineData("DUAL", 0.5, 2.0)]
    [InlineData("DUAL", 0.5, null)]
    [InlineData("DUAL", null, null)]
    [InlineData("FAST", 2.0, null)]
    public void MapBoluses_KeepsOneKeyForARunningBolusWithNoId_WhileItsAmountGrows(
        string bolusType, double? programmedFast, double? programmedExtended)
    {
        var syncs = new[] { 0.5, 1.0, 1.5 }
            .Select(delivered => CareLinkTreatmentMapper.MapBoluses(
                Data(BolusWithNoId(bolusType, delivered, programmedFast, programmedExtended)), NoOffset).Single())
            .ToList();

        syncs.Select(bolus => bolus.SyncIdentifier).Distinct().Should().ContainSingle();
        syncs.Select(bolus => bolus.Insulin).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("FAST", 0.3, "FAST", 2.0)]
    [InlineData("FAST", null, "FAST", null)]
    [InlineData("FAST", 0.0, "FAST", 0.0)]
    [InlineData("FAST", 0.3, "SQUARE", null)]
    public void MapBoluses_KeepsTwoBolusesWithNoIdAtOneSecondApart(
        string firstType, double? firstProgrammed, string secondType, double? secondProgrammed)
    {
        CareLinkTreatmentMapper.MapBoluses(
                Data(BolusWithNoId(firstType, 0.3, firstProgrammed), BolusWithNoId(secondType, 2, secondProgrammed)), NoOffset)
            .Select(bolus => bolus.SyncIdentifier).Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    /// <summary>The key a finished bolus with no id is stored under, as an exact string.</summary>
    [Fact]
    public void MapBoluses_KeysAFinishedBolusWithNoId_ByItsTypeAndAmount() =>
        CareLinkTreatmentMapper.MapBoluses(Data(BolusWithNoId("SQUARE", 1.5, programmedExtended: 1.5)), NoOffset)
            .Single().SyncIdentifier.Should().Be("carelink:insulin:Square:1.5:1781092765000");

    [Fact]
    public void Boluses_SyncIdentifier_IsIndependentOfArrayIndex()
    {
        CareLinkMarker MakeAt(int index) => new()
        {
            Type = "INSULIN",
            DateTime = "2026-06-10T11:59:25",
            Id = 120,
            BolusType = "FAST",
            ActivationType = "MANUAL",
            ProgrammedFastAmount = 0.8,
            DeliveredFastAmount = 0.8,
            Index = index,
        };

        var atZero = CareLinkTreatmentMapper.MapBoluses(Data(MakeAt(0)), NoOffset).Single();
        var atNine = CareLinkTreatmentMapper.MapBoluses(Data(MakeAt(9)), NoOffset).Single();

        atZero.SyncIdentifier.Should().Be(atNine.SyncIdentifier);
        atZero.SyncIdentifier.Should().NotContain("0:0").And.StartWith("carelink:insulin:120:");
    }

    [Fact]
    public void MapBoluses_TwoWithNoIdAtTheSameSecond_KeepKeysOfTheirOwn()
    {
        CareLinkMarker Marker(double units, string activation) => new()
        {
            Type = "INSULIN", DateTime = "2026-06-10T11:59:25", BolusType = "FAST", ActivationType = activation,
            ProgrammedFastAmount = units, DeliveredFastAmount = units,
        };

        CareLinkTreatmentMapper.MapBoluses(Data(Marker(0.3, "AUTOCORRECTION"), Marker(2, "MANUAL")), NoOffset)
            .Select(bolus => bolus.SyncIdentifier).Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void TempBasals_AreKeyedOnTheirStart_WhateverTheMarkerIdIndexOrNextMarker()
    {
        var alone = Data(
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:54:39", Id = 119, BolusAmount = 0.275, Index = 0 });
        var followed = Data(
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:51:00", Id = 7, BolusAmount = 0.2, Index = 0 },
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:54:39", Id = 1, BolusAmount = 0.3, Index = 1 },
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:57:00", Id = 2, BolusAmount = 0.1, Index = 2 });

        var once = CareLinkTreatmentMapper.MapTempBasals(alone, NoOffset).Single();
        var again = CareLinkTreatmentMapper.MapTempBasals(followed, NoOffset)[1];

        once.LegacyId.Should().Be("carelink_autobasal_1781092479000");
        once.SyncIdentifier.Should().Be(once.LegacyId);
        again.LegacyId.Should().Be(once.LegacyId);
        again.SyncIdentifier.Should().Be(once.SyncIdentifier);
    }

    [Fact]
    public void TempBasals_KeyOnTheUtcStart_AfterThePumpOffset()
    {
        var data = Data(
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T21:54:39", BolusAmount = 0.275 });

        var basal = CareLinkTreatmentMapper.MapTempBasals(data, TimeSpan.FromHours(10).TotalMilliseconds).Single();

        basal.LegacyId.Should().Be("carelink_autobasal_1781092479000");
    }

    [Fact]
    public void CarbIntakes_SyncIdentifier_IsIndependentOfArrayIndex()
    {
        CareLinkMarker MakeAt(int index) => new()
        {
            Type = "MEAL",
            DateTime = "2026-06-10T12:19:35",
            Amount = 40,
            Index = index,
        };

        var atZero = CareLinkTreatmentMapper.MapCarbIntakes(Data(MakeAt(0)), NoOffset).Single();
        var atSeven = CareLinkTreatmentMapper.MapCarbIntakes(Data(MakeAt(7)), NoOffset).Single();

        atZero.SyncIdentifier.Should().Be(atSeven.SyncIdentifier);
        atZero.SyncIdentifier.Should().StartWith("carelink:meal:");
    }

    [Fact]
    public void Mappers_ReturnEmpty_WhenNoMarkers()
    {
        var empty = new CareLinkData();
        CareLinkTreatmentMapper.MapBoluses(empty, NoOffset).Should().BeEmpty();
        CareLinkTreatmentMapper.MapCarbIntakes(empty, NoOffset).Should().BeEmpty();
        CareLinkTreatmentMapper.MapTempBasals(empty, NoOffset).Should().BeEmpty();
    }

    [Fact]
    public void MapBoluses_LeavesOutOnlyTheMarker_ThatHasNoReadableTimeOrNoInsulin()
    {
        CareLinkMarker Marker(long id, string? time) => new()
        {
            Type = "INSULIN",
            DateTime = time,
            Id = id,
            BolusType = "FAST",
            ProgrammedFastAmount = id,
            DeliveredFastAmount = id,
        };

        CareLinkTreatmentMapper.MapBoluses(
                Data(Marker(1, "2026-06-10T11:00:00"), Marker(2, "no time"), Marker(0, "2026-06-10T11:15:00"),
                    Marker(3, "2026-06-10T11:30:00")), NoOffset)
            .Select(bolus => bolus.Insulin).Should().Equal(1, 3);
    }

    [Fact]
    public void MapCarbIntakes_LeavesOutOnlyTheMeal_ThatHasNoReadableTimeOrNoAmount()
    {
        CareLinkMarker Meal(double? amount, string time) => new() { Type = "MEAL", DateTime = time, Amount = amount };

        CareLinkTreatmentMapper.MapCarbIntakes(
                Data(Meal(null, "2026-06-10T11:00:00"), Meal(20, "no time"), Meal(1, "2026-06-10T11:30:00")), NoOffset)
            .Select(meal => meal.Carbs).Should().Equal(1);
    }

    [Fact]
    public void MapTempBasals_LeavesOutOnlyTheDelivery_ThatHasNoReadableTimeOrNoAmount()
    {
        CareLinkMarker Delivery(double? amount, string time) => new() { Type = "AUTO_BASAL_DELIVERY", DateTime = time, BolusAmount = amount };

        CareLinkTreatmentMapper.MapTempBasals(
                Data(Delivery(0.2, "no time"), Delivery(null, "2026-06-10T11:00:00"), Delivery(0.1, "2026-06-10T11:05:00")), NoOffset)
            .Should().ContainSingle().Which.StartTimestamp.Should().Be(new DateTime(2026, 6, 10, 11, 5, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void MapTempBasals_EndsADelivery_OnlyAtAnotherDelivery()
    {
        var first = CareLinkTreatmentMapper.MapTempBasals(
            Data(
                new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:00:00", BolusAmount = 0.3 },
                new CareLinkMarker { Type = "MEAL", DateTime = "2026-06-10T11:01:00", Amount = 40 },
                new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:04:00", BolusAmount = 0.1 }), NoOffset)[0];

        first.EndTimestamp.Should().Be(new DateTime(2026, 6, 10, 11, 4, 0, DateTimeKind.Utc));
        first.Rate.Should().BeApproximately(4.5, 1e-9);
    }

    [Theory]
    [InlineData("2026-06-10T11:01:30", 2.0)]
    [InlineData("2026-06-10T11:00:00", null)]
    public void MapTempBasals_GivesAFiniteRate_HoweverCloseTheNextDeliveryIs(string next, double? expected)
    {
        var first = CareLinkTreatmentMapper.MapTempBasals(
            Data(
                new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = "2026-06-10T11:00:00", BolusAmount = 0.05 },
                new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = next, BolusAmount = 0.1 }), NoOffset)[0];

        double.IsFinite(first.Rate!.Value).Should().BeTrue();
        if (expected is { } rate)
            first.Rate.Should().BeApproximately(rate, 1e-9);
    }

    [Fact]
    public void MapTempBasals_EndsEachDeliveryAtTheNextInTime_WhateverTheOrderOfTheMarkers()
    {
        CareLinkMarker Marker(string time) => new() { Type = "AUTO_BASAL_DELIVERY", DateTime = time, BolusAmount = 0.1 };

        var basals = CareLinkTreatmentMapper.MapTempBasals(
            Data(Marker("2026-06-10T11:08:00"), Marker("2026-06-10T11:04:00"), Marker("2026-06-10T11:00:00")), NoOffset);

        basals.Select(basal => (basal.StartTimestamp.Minute, basal.EndTimestamp!.Value.Minute)).Should().Equal((0, 4), (4, 8), (8, 13));
        basals.Select(basal => basal.Rate!.Value).Should().BeEquivalentTo(
            [1.5, 1.5, 1.2],
            options => options.WithStrictOrdering().Using<double>(rate => rate.Subject.Should().BeApproximately(rate.Expectation, 1e-9)).WhenTypeIs<double>());
    }

    [Theory]
    [InlineData("someday", 2.0, true)]
    [InlineData(null, 2.0, true)]
    [InlineData("someday", null, true)]
    [InlineData("someday", 0.0, false)]
    [InlineData("2026-06-10T11:59:25", null, true)]
    [InlineData("2026-06-10T11:59:25", 2.0, false)]
    [InlineData("2026-06-10T11:59:25", 0.0, false)]
    public void AMarkerWithNoAmountOrThatGaveInsulinAtNoTime_IsUnread(string? time, double? amount, bool isUnread)
    {
        var data = Data(
            new CareLinkMarker { Type = "INSULIN", DateTime = time, Id = 1, BolusType = "NORMAL", DeliveredFastAmount = amount },
            new CareLinkMarker { Type = "AUTO_BASAL_DELIVERY", DateTime = time, Id = 2, BolusAmount = amount });
        List<FeedRecord> boluses = [], basals = [];

        var mappedBoluses = CareLinkTreatmentMapper.MapBoluses(data, NoOffset, boluses);
        var mappedBasals = CareLinkTreatmentMapper.MapTempBasals(data, NoOffset, basals);

        boluses.Should().ContainSingle().Which.IsUnread.Should().Be(isUnread);
        basals.Should().ContainSingle().Which.IsUnread.Should().Be(isUnread);
        if (isUnread)
        {
            mappedBoluses.Should().BeEmpty();
            mappedBasals.Should().BeEmpty();
        }
    }
}
