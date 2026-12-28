using FluentAssertions;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Mappers;

public class StateSpanMapperTests
{
    private static MyLifeEvent CreateBasalRateEvent(
        long eventDateTime,
        double rate,
        bool isTempBasalRate = false)
    {
        var info = isTempBasalRate
            ? $"{{\"BasalRate\": {rate}, \"IsTempBasalRate\": true}}"
            : $"{{\"BasalRate\": {rate}}}";

        return new MyLifeEvent
        {
            EventTypeId = MyLifeEventType.BasalRate,
            EventDateTime = eventDateTime,
            InformationFromDevice = info,
            PatientId = "test-patient",
            DeviceId = "test-device",
            CRC32Checksum = 12345
        };
    }

    private static MyLifeEvent CreateTempBasalEvent(
        long eventDateTime,
        double rate,
        double? minutes = null,
        double? percent = null)
    {
        var parts = new List<string> { $"\"ValueInUperH\": {rate}" };
        if (minutes.HasValue) parts.Add($"\"Minutes\": {minutes.Value}");
        if (percent.HasValue) parts.Add($"\"Percentage\": {percent.Value}");

        return new MyLifeEvent
        {
            EventTypeId = MyLifeEventType.TempBasal,
            EventDateTime = eventDateTime,
            InformationFromDevice = "{" + string.Join(", ", parts) + "}",
            PatientId = "test-patient",
            DeviceId = "test-device",
            CRC32Checksum = 12346
        };
    }

    private static MyLifeEvent CreateBasalAmountEvent(
        long eventDateTime,
        double insulin)
    {
        return new MyLifeEvent
        {
            EventTypeId = MyLifeEventType.Basal,
            EventDateTime = eventDateTime,
            Value = insulin.ToString(),
            PatientId = "test-patient",
            DeviceId = "test-device",
            CRC32Checksum = 12347
        };
    }

    // Convert DateTime to MyLife ticks (Unix milliseconds * 10_000)
    private static long ToMyLifeTicks(DateTime dt)
    {
        return new DateTimeOffset(dt, TimeSpan.Zero).ToUnixTimeMilliseconds() * 10_000;
    }

    /// <summary>mylife can send an event twice.</summary>
    [Theory]
    [InlineData(MyLifeEventType.BasalRate)]
    [InlineData(MyLifeEventType.Basal)]
    [InlineData(MyLifeEventType.TempBasal)]
    public void MapTempBasals_AnEventSentTwice_IsOneRecordUntilTheNextRate(MyLifeEventType type)
    {
        var start = new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc);
        MyLifeEvent At(DateTime at, double rate) => type switch
        {
            MyLifeEventType.BasalRate => CreateBasalRateEvent(ToMyLifeTicks(at), rate),
            MyLifeEventType.Basal => CreateBasalAmountEvent(ToMyLifeTicks(at), rate),
            _ => CreateTempBasalEvent(ToMyLifeTicks(at), rate),
        };

        var mapped = MyLifeStateSpanMapper
            .MapTempBasals([At(start, 0.8), At(start, 0.8), At(start.AddHours(1), 1.2)]).ToList();

        mapped.Select(t => (t.StartTimestamp, t.EndTimestamp, t.Rate)).Should().Equal(
            (start, start.AddHours(1), 0.8), (start.AddHours(1), null, 1.2));
    }

    [Fact]
    public void MapTempBasals_ADeletedCopyBeforeALiveOne_LeavesTheLiveOne()
    {
        var at = ToMyLifeTicks(new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc));
        var deleted = CreateBasalRateEvent(at, 0.8);
        deleted.Deleted = true;

        MyLifeStateSpanMapper.MapTempBasals([deleted, CreateBasalRateEvent(at, 0.8)])
            .Should().ContainSingle().Which.Rate.Should().Be(0.8);
    }

    [Fact]
    public void MapTempBasals_BasalRateEvent_CreatesTempBasalWithScheduledOrigin()
    {
        // Arrange
        var eventTime = DateTime.UtcNow.AddHours(-1);
        var events = new[]
        {
            CreateBasalRateEvent(ToMyLifeTicks(eventTime), 1.5)
        };

        // Act
        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        // Assert
        tempBasals.Should().HaveCount(1);
        var record = tempBasals[0];
        record.Rate.Should().Be(1.5);
        record.Origin.Should().Be(TempBasalOrigin.Scheduled);
    }

    [Theory]
    [InlineData("\"True\"", TempBasalOrigin.Algorithm)]
    [InlineData("\"false\"", TempBasalOrigin.Scheduled)]
    [InlineData("null", TempBasalOrigin.Scheduled)]
    public void MapTempBasals_TheTemporaryMarkCanBeATextAndMissing(string mark, TempBasalOrigin expected)
    {
        var rate = CreateBasalRateEvent(ToMyLifeTicks(new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc)), 1);
        rate.InformationFromDevice = $$"""{"BasalRate": 1, "IsTempBasalRate": {{mark}}}""";

        MyLifeStateSpanMapper.MapTempBasals([rate]).Should().ContainSingle().Which.Origin.Should().Be(expected);
    }

    [Fact]
    public void MapTempBasals_TempBasalRateEvent_SetsOriginToAlgorithm()
    {
        // Arrange
        var eventTime = DateTime.UtcNow.AddHours(-1);
        var events = new[]
        {
            CreateBasalRateEvent(ToMyLifeTicks(eventTime), 2.0, isTempBasalRate: true)
        };

        // Act
        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        // Assert
        tempBasals.Should().HaveCount(1);
        var record = tempBasals[0];
        record.Origin.Should().Be(TempBasalOrigin.Algorithm);
    }

    [Theory]
    [InlineData(false, TempBasalOrigin.Scheduled)]
    [InlineData(true, TempBasalOrigin.Algorithm)]
    public void MapTempBasals_ZeroRate_IsARateNotASuspension(bool isTempBasalRate, TempBasalOrigin expected)
    {
        // A CamAPS 0 U/h decision (and a 0 U/h profile segment) used to surface as "Suspended";
        // mylife reports real suspensions as PumpSuspend/PumpResume events instead.
        var eventTime = DateTime.UtcNow.AddHours(-1);
        var events = new[]
        {
            CreateBasalRateEvent(ToMyLifeTicks(eventTime), 0, isTempBasalRate)
        };

        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        tempBasals.Should().HaveCount(1);
        var record = tempBasals[0];
        record.Rate.Should().Be(0);
        record.Origin.Should().Be(expected);
    }

    [Theory]
    [InlineData(0.0, null)]
    [InlineData(1.0, 0.0)]
    public void MapTempBasals_ZeroTempBasalProgram_StaysManual(double rate, double? percent)
    {
        var eventTime = DateTime.UtcNow.AddHours(-1);
        var events = new[]
        {
            CreateTempBasalEvent(ToMyLifeTicks(eventTime), rate, minutes: 30, percent: percent)
        };

        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        tempBasals.Should().HaveCount(1);
        tempBasals[0].Origin.Should().Be(TempBasalOrigin.Manual);
    }

    [Theory]
    [InlineData("""{"Percentage": 50, "Minutes": 30}""", null)]
    [InlineData("""{"Percentage": 100, "Minutes": 30}""", null)]
    [InlineData("""{"Percentage": 0, "Minutes": 30}""", 0.0)]
    [InlineData("""{"Percentage": "0", "Minutes": 30}""", 0.0)]
    [InlineData("""{"Percentage": "none", "Minutes": 30}""", null)]
    [InlineData("""{"Minutes": 30}""", null)]
    [InlineData("""{"ValueInUperH": 0.5, "Percentage": 0, "Minutes": 30}""", 0.5)]
    [InlineData("""{"ValueInUperH": "none", "Minutes": 30}""", null)]
    [InlineData("""{"ValueInUperH": -1, "Minutes": 30}""", null)]
    [InlineData("""{"ValueInUperH": 0, "Minutes": 30}""", 0.0)]
    public void MapTempBasals_TempBasalProgram_IsZeroOnlyWhenItSaysSo(string info, double? expected)
    {
        var start = new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
        var ev = new MyLifeEvent
        {
            EventTypeId = MyLifeEventType.TempBasal,
            EventDateTime = ToMyLifeTicks(start),
            InformationFromDevice = info,
            PatientId = "test-patient",
            DeviceId = "test-device",
            CRC32Checksum = 12346
        };

        var record = MyLifeStateSpanMapper.MapTempBasals([ev]).Should().ContainSingle().Subject;

        record.Rate.Should().Be(expected);
        record.Origin.Should().Be(TempBasalOrigin.Manual);
        record.EndTimestamp.Should().Be(start.AddMinutes(30));
    }

    [Fact]
    public void MapTempBasals_TempBasalEvent_SetsOriginToManual()
    {
        // Arrange
        var eventTime = DateTime.UtcNow.AddHours(-1);
        var events = new[]
        {
            CreateTempBasalEvent(ToMyLifeTicks(eventTime), 1.5, minutes: 60)
        };

        // Act
        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        // Assert
        tempBasals.Should().HaveCount(1);
        var record = tempBasals[0];
        record.Rate.Should().Be(1.5);
        record.Origin.Should().Be(TempBasalOrigin.Manual);
    }

    [Fact]
    public void MapTempBasals_TempBasalWithDuration_SetsEndMills()
    {
        // Arrange
        var eventTime = DateTime.UtcNow.AddHours(-1);
        var events = new[]
        {
            CreateTempBasalEvent(ToMyLifeTicks(eventTime), 1.5, minutes: 30)
        };

        // Act
        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        // Assert
        tempBasals.Should().HaveCount(1);
        var record = tempBasals[0];
        record.EndMills.Should().NotBeNull();
        var expectedEnd = new DateTimeOffset(eventTime).ToUnixTimeMilliseconds() + (30 * 60 * 1000);
        record.EndMills.Should().Be(expectedEnd);
    }

    [Fact]
    public void MapTempBasals_ConsecutiveRecords_SetsEndMillsOnPreviousRecords()
    {
        // Arrange
        var time1 = DateTime.UtcNow.AddHours(-3);
        var time2 = DateTime.UtcNow.AddHours(-2);
        var time3 = DateTime.UtcNow.AddHours(-1);

        var events = new[]
        {
            CreateBasalRateEvent(ToMyLifeTicks(time1), 1.0),
            CreateBasalRateEvent(ToMyLifeTicks(time2), 1.5),
            CreateBasalRateEvent(ToMyLifeTicks(time3), 2.0),
        };

        // Act
        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        // Assert
        tempBasals.Should().HaveCount(3);

        // First record should end when second starts
        tempBasals[0].EndMills.Should().Be(tempBasals[1].StartMills);

        // Second record should end when third starts
        tempBasals[1].EndMills.Should().Be(tempBasals[2].StartMills);

        // Third record (most recent) should be open-ended
        tempBasals[2].EndMills.Should().BeNull();
    }

    [Fact]
    public void MapTempBasals_BasalAmountEvent_CreatesTempBasalWithScheduledOrigin()
    {
        // Arrange
        var eventTime = DateTime.UtcNow.AddHours(-1);
        var events = new[]
        {
            CreateBasalAmountEvent(ToMyLifeTicks(eventTime), 1.0)
        };

        // Act
        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        // Assert
        tempBasals.Should().HaveCount(1);
        var record = tempBasals[0];
        record.Rate.Should().Be(1.0);
        record.Origin.Should().Be(TempBasalOrigin.Scheduled);
    }

    [Fact]
    public void MapTempBasals_DeletedEvents_AreIgnored()
    {
        // Arrange
        var eventTime = DateTime.UtcNow.AddHours(-1);
        var events = new[]
        {
            new MyLifeEvent
            {
                EventTypeId = MyLifeEventType.BasalRate,
                EventDateTime = ToMyLifeTicks(eventTime),
                InformationFromDevice = "{\"BasalRate\": 1.5}",
                Deleted = true,
                PatientId = "test-patient",
                DeviceId = "test-device",
                CRC32Checksum = 12345
            }
        };

        // Act
        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        // Assert
        tempBasals.Should().BeEmpty();
    }

    [Fact]
    public void MapTempBasals_MixedEventTypes_SkipsBasalWhenBasalRatePresent()
    {
        // Arrange — when BasalRate events exist, Basal (amount) events are
        // redundant delivery confirmations and should be skipped.
        var time1 = DateTime.UtcNow.AddHours(-3);
        var time2 = DateTime.UtcNow.AddHours(-2);
        var time3 = DateTime.UtcNow.AddHours(-1);

        var events = new[]
        {
            CreateBasalRateEvent(ToMyLifeTicks(time1), 1.0),
            CreateTempBasalEvent(ToMyLifeTicks(time2), 2.0, minutes: 30),
            CreateBasalAmountEvent(ToMyLifeTicks(time3), 0.5),
        };

        // Act
        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        // Assert — Basal event skipped because BasalRate events are present
        tempBasals.Should().HaveCount(2);
        tempBasals[0].Origin.Should().Be(TempBasalOrigin.Scheduled);
        tempBasals[1].Origin.Should().Be(TempBasalOrigin.Manual);
    }

    [Fact]
    public void MapTempBasals_EventsNotInOrder_SortsBeforeProcessing()
    {
        // Arrange - events not in chronological order
        var time1 = DateTime.UtcNow.AddHours(-3);
        var time2 = DateTime.UtcNow.AddHours(-2);
        var time3 = DateTime.UtcNow.AddHours(-1);

        var events = new[]
        {
            CreateBasalRateEvent(ToMyLifeTicks(time3), 3.0), // Latest first
            CreateBasalRateEvent(ToMyLifeTicks(time1), 1.0), // Earliest
            CreateBasalRateEvent(ToMyLifeTicks(time2), 2.0), // Middle
        };

        // Act
        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        // Assert
        tempBasals.Should().HaveCount(3);

        // Should be sorted by StartMills
        tempBasals[0].StartMills.Should().BeLessThan(tempBasals[1].StartMills);
        tempBasals[1].StartMills.Should().BeLessThan(tempBasals[2].StartMills);

        // End times should chain correctly
        tempBasals[0].EndMills.Should().Be(tempBasals[1].StartMills);
        tempBasals[1].EndMills.Should().Be(tempBasals[2].StartMills);
    }

    [Fact]
    public void MapTempBasals_TempBasalRecords_HaveRequiredFields()
    {
        // Arrange
        var eventTime = DateTime.UtcNow.AddHours(-1);
        var events = new[]
        {
            CreateBasalRateEvent(ToMyLifeTicks(eventTime), 1.5)
        };

        // Act
        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        // Assert
        tempBasals.Should().HaveCount(1);
        var record = tempBasals[0];
        record.StartMills.Should().BeGreaterThan(0);
        record.Rate.Should().Be(1.5);
        record.LegacyId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void MapTempBasals_ZeroBasalAmount_StaysScheduled()
    {
        // Arrange
        var eventTime = DateTime.UtcNow.AddHours(-1);
        var events = new[]
        {
            CreateBasalAmountEvent(ToMyLifeTicks(eventTime), 0)
        };

        // Act
        var tempBasals = MyLifeStateSpanMapper.MapTempBasals(events).ToList();

        // Assert
        tempBasals.Should().HaveCount(1);
        var record = tempBasals[0];
        record.Rate.Should().Be(0);
        record.Origin.Should().Be(TempBasalOrigin.Scheduled);
    }
}
