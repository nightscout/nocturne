using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class DeviceEventPrecedenceTests
{
    private const DeviceEventType Refill = DeviceEventType.ReservoirChange;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(DeduplicationInput.UnknownDataSource)]
    [InlineData(DataSources.ManualEntry)]
    [InlineData("MANUAL")]
    [InlineData(DataSources.Careportal)]
    [InlineData(DataSources.Tracker)]
    public void AnEntryWithNoUploaderOrFromTheApp_IsAPersonsEntry(string? dataSource)
    {
        DeviceEventPrecedence.Rank(Refill, dataSource, isInferred: false).Should().Be(DeviceEventPrecedence.PersonsEntry);
    }

    [Theory]
    [InlineData(DataSources.GlookoConnector)]
    [InlineData(DataSources.CareLinkConnector)]
    public void AnEventAConnectorOrUploaderSent_IsRecorded(string dataSource)
    {
        DeviceEventPrecedence.Rank(Refill, dataSource, isInferred: false).Should().Be(DeviceEventPrecedence.Recorded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(DataSources.ManualEntry)]
    [InlineData(DataSources.CareLinkConnector)]
    public void AnInference_RanksLast_WhateverItsSource(string? dataSource)
    {
        DeviceEventPrecedence.Rank(Refill, dataSource, isInferred: true).Should().Be(DeviceEventPrecedence.Inferred);
    }

    [Fact]
    public void APersonsEntry_OutranksTheVendorEvent_WhichOutranksTheInference()
    {
        DeviceEventPrecedence.PersonsEntry.Should().BeLessThan(DeviceEventPrecedence.Recorded);
        DeviceEventPrecedence.Recorded.Should().BeLessThan(DeviceEventPrecedence.Inferred);
    }

    [Theory]
    [InlineData(DeviceEventType.ReservoirChange, true)]
    [InlineData(DeviceEventType.InsulinChange, true)]
    [InlineData(DeviceEventType.PumpBatteryChange, true)]
    [InlineData(DeviceEventType.SensorStart, true)]
    [InlineData(DeviceEventType.SiteChange, false)]
    [InlineData(DeviceEventType.SensorChange, false)]
    [InlineData(DeviceEventType.PodChange, false)]
    public void OnlyTheKindsAChangeCanBeInferredFor_AreCovered(DeviceEventType eventType, bool covered)
    {
        DeviceEventPrecedence.Covers(eventType).Should().Be(covered);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(DataSources.GlookoConnector, false)]
    [InlineData(DataSources.CareLinkConnector, true)]
    public void EveryRecordOfAKindNotCovered_RanksAlike(string? dataSource, bool isInferred)
    {
        DeviceEventPrecedence.Rank(DeviceEventType.SiteChange, dataSource, isInferred)
            .Should().Be(DeviceEventPrecedence.Rank(DeviceEventType.SiteChange, null, false));
    }

    [Theory]
    [InlineData(true, DataSources.CareLinkConnector, true)]
    [InlineData(false, DataSources.SensorSessionInference, true)]
    [InlineData(false, DataSources.XDrip, false)]
    [InlineData(false, null, false)]
    public void IsInferred_ReadsTheFlag_OrTheSensorSessionInferenceAsTheSource(bool flag, string? dataSource, bool inferred)
    {
        DeviceEventPrecedence.IsInferred(flag, dataSource).Should().Be(inferred);
    }
}
