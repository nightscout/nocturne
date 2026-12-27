using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Tests.Shared.Logging;
using Xunit;
using Activity = Nocturne.Core.Models.Activity;

namespace Nocturne.API.Tests.Services.Legacy;

[Trait("Category", "Unit")]
public class DocumentProcessingServiceClockTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 34, 56, 789, TimeSpan.Zero);

    private readonly DocumentProcessingService _service = new(
        new FakeTimeProvider(Now), NullLogger<DocumentProcessingService>.Instance);

    [Fact]
    public void ProcessTimestamp_WithNoTimestamp_StampsTheClock()
    {
        var activity = new Activity { CreatedAt = null };

        _service.ProcessTimestamp(activity);

        activity.Mills.Should().Be(Now.ToUnixTimeMilliseconds());
        activity.CreatedAt.Should().Be("2026-10-20T12:34:56.789Z");
        activity.UtcOffset.Should().Be(0);
    }

    /// <summary>A time in microseconds, sent as if it were in milliseconds.</summary>
    private const long Microseconds = 1_767_268_800_000_000;

    [Theory]
    [InlineData(Microseconds, null)]
    [InlineData(-Microseconds, null)]
    [InlineData(Microseconds, "not a timestamp")]
    [InlineData(Microseconds, "2026-01-01T12:00:00Z")]
    [InlineData(Microseconds, "2026-01-01T12:00:00")]
    public void ProcessTimestamp_WithATimeNoDateCanHold_LeavesItForTheWriteToRefuse(long mills, string? createdAt)
    {
        IProcessableDocument[] documents =
        [
            new Treatment { Mills = mills, CreatedAt = createdAt },
            new Entry { Mills = mills, CreatedAt = createdAt },
            new Activity { Mills = mills, CreatedAt = createdAt },
        ];

        foreach (var document in documents)
        {
            _service.ProcessTimestamp(document);

            document.Mills.Should().Be(mills);
            document.CreatedAt.Should().Be(createdAt);
        }
    }

    [Theory]
    [InlineData(0, Microseconds, "2026-01-01T12:00:00Z")]
    [InlineData(Microseconds, 0, "2026-01-01T14:00:00+02:00")]
    public void ProcessTimestamp_WithACreatedAtThatRulesOverABadTime_DatesATreatmentByIt(long mills, long date, string createdAt)
    {
        var treatment = new Treatment { Mills = mills, Date = date, CreatedAt = createdAt };

        _service.ProcessTimestamp(treatment);

        treatment.Mills.Should().Be(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableCreatedAt_FallsBackToTheClock()
    {
        var activity = new Activity { CreatedAt = "not a timestamp" };

        _service.ProcessTimestamp(activity);

        activity.Mills.Should().Be(Now.ToUnixTimeMilliseconds());
        activity.CreatedAt.Should().Be("2026-10-20T12:34:56.789Z");
    }

    [Theory]
    [InlineData("x+1")]
    [InlineData("2026-13-45T10:00:00-05:00")]
    [InlineData("2026-13-45T10:00:00+05:00")]
    public void ProcessTimestamp_WithAnUnparseableOffsetCreatedAt_DatesItNow(string createdAt)
    {
        var treatment = new Treatment { CreatedAt = createdAt, Mills = 0 };

        _service.ProcessTimestamp(treatment);

        treatment.Mills.Should().Be(Now.ToUnixTimeMilliseconds());
        treatment.CreatedAt.Should().Be("2026-10-20T12:34:56.789Z");
        treatment.UtcOffset.Should().Be(0);
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableOffsetCreatedAtOnAnEntry_DatesItNow()
    {
        var entry = new Entry { CreatedAt = "x+1", Mills = 0 };

        _service.ProcessTimestamp(entry);

        entry.Mills.Should().Be(Now.ToUnixTimeMilliseconds());
        entry.CreatedAt.Should().Be("2026-10-20T12:34:56.789Z");
        entry.UtcOffset.Should().Be(0);
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableOffsetCreatedAtOnAnEntryWithATime_KeepsTheTime()
    {
        var past = Now.AddHours(-3).ToUnixTimeMilliseconds();
        var entry = new Entry { Date = DateTimeOffset.FromUnixTimeMilliseconds(past).UtcDateTime, Sgv = 120, CreatedAt = "x+1" };

        _service.ProcessTimestamp(entry);

        entry.Mills.Should().Be(past);
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableOffsetCreatedAtOnATreatmentWithATime_KeepsTheTime()
    {
        var past = Now.AddHours(-3).ToUnixTimeMilliseconds();
        var treatment = new Treatment { Mills = past, CreatedAt = "x+1" };

        _service.ProcessTimestamp(treatment);

        treatment.Mills.Should().Be(past);
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableOffsetCreatedAtOnAnActivity_DatesItNow()
    {
        var activity = new Activity { CreatedAt = "x+1" };

        _service.ProcessTimestamp(activity);

        activity.Mills.Should().Be(Now.ToUnixTimeMilliseconds());
        activity.CreatedAt.Should().Be("2026-10-20T12:34:56.789Z");
        activity.UtcOffset.Should().Be(0);
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableOffsetCreatedAt_WarnsOnce()
    {
        var logger = new Mock<ILogger<DocumentProcessingService>>();
        var service = new DocumentProcessingService(new FakeTimeProvider(Now), logger.Object);

        service.ProcessTimestamp(new Treatment { CreatedAt = "x+1" });

        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains("x+1")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("not a timestamp")]
    [InlineData("12345")]
    public void ProcessTimestamp_WithAnUnparseableCreatedAtOnAnEntryWithADate_KeepsTheDate(string createdAt)
    {
        var past = Now.AddHours(-3);
        var entry = new Entry { Date = past.UtcDateTime, Sgv = 120, CreatedAt = createdAt };

        _service.ProcessTimestamp(entry);

        entry.Mills.Should().Be(past.ToUnixTimeMilliseconds());
        entry.CreatedAt.Should().Be("2026-10-20T09:34:56.789Z");
        entry.UtcOffset.Should().Be(0);
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableCreatedAtOnAnEntryWithADateString_KeepsTheDate()
    {
        var entry = new Entry { DateString = "2026-10-20T09:34:56.789Z", Sgv = 120, CreatedAt = "garbage" };

        _service.ProcessTimestamp(entry);

        entry.Mills.Should().Be(Now.AddHours(-3).ToUnixTimeMilliseconds());
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableCreatedAtOnAnEntryWithNoTime_DatesItNow()
    {
        var entry = new Entry { Sgv = 120, CreatedAt = "garbage" };

        _service.ProcessTimestamp(entry);

        entry.Mills.Should().Be(Now.ToUnixTimeMilliseconds());
        entry.CreatedAt.Should().Be("2026-10-20T12:34:56.789Z");
    }

    [Theory]
    [InlineData("2026-10-20T10:00:00+05:00")]
    [InlineData("2026-10-20T07:00:00.000-02:00")]
    [InlineData("Tue Oct 20 2026 20:00:00 GMT+0800 (Australian Western Standard Time)")]
    [InlineData("Tue Oct 20 2026 12:00:00")]
    public void ProcessTimestamp_WithAParseableCreatedAtOnAnEntryWithADate_KeepsTheDate(string createdAt)
    {
        var past = Now.AddHours(-3);
        var entry = new Entry { Date = past.UtcDateTime, Sgv = 120, CreatedAt = createdAt };

        _service.ProcessTimestamp(entry);

        entry.Mills.Should().Be(past.ToUnixTimeMilliseconds());
        entry.CreatedAt.Should().Be("2026-10-20T09:34:56.789Z");
        entry.UtcOffset.Should().Be(0);
    }

    [Fact]
    public void ProcessTimestamp_WithACreatedAtOnAnEntryWithAClientOffset_KeepsTheClientOffset()
    {
        var entry = new Entry
        {
            Date = Now.AddHours(-3).UtcDateTime,
            Sgv = 120,
            UtcOffset = -300,
            CreatedAt = "2026-10-20T10:00:00+05:00",
        };

        _service.ProcessTimestamp(entry);

        entry.Mills.Should().Be(Now.AddHours(-3).ToUnixTimeMilliseconds());
        entry.UtcOffset.Should().Be(-300);
    }

    [Theory]
    [InlineData(-300, -300)]
    [InlineData(null, 0)]
    public void ProcessEntry_WithADateStringNamingAnOffset_KeepsTheClientOffsetOrZero(int? clientOffset, int expected)
    {
        var entry = new Entry
        {
            Date = Now.AddHours(-3).UtcDateTime,
            Sgv = 120,
            UtcOffset = clientOffset,
            DateString = "2026-10-20T11:34:56.789+02:00",
        };

        _service.ProcessEntry(entry);

        entry.Mills.Should().Be(Now.AddHours(-3).ToUnixTimeMilliseconds());
        entry.UtcOffset.Should().Be(expected);
    }

    [Theory]
    [InlineData("2026-12-11 10:00:00")]
    [InlineData("2026-12-11")]
    [InlineData("2026-12-11T10:00:00Z")]
    public void ProcessTimestamp_WithACreatedAtNamingNoOffsetOnATreatmentWithMills_KeepsMills(string createdAt)
    {
        var past = Now.AddHours(-3).ToUnixTimeMilliseconds();
        var treatment = new Treatment { Mills = past, CreatedAt = createdAt };

        _service.ProcessTimestamp(treatment);

        treatment.Mills.Should().Be(past);
    }

    [Theory]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT-0500 (Eastern Standard Time)")]
    [InlineData("2026-12-11T10:00:00-05:00[America/Toronto]")]
    [InlineData("2026-12-11T10:00:00-05:00[America/New_York]")]
    public void ProcessTimestamp_WithANegativeOffsetCreatedAtOnATreatmentWithNoTime_StoresTheOffset(string createdAt)
    {
        var treatment = new Treatment { CreatedAt = createdAt };

        _service.ProcessTimestamp(treatment);

        treatment.Mills.Should().Be(new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
        treatment.UtcOffset.Should().Be(-300);
    }

    [Theory]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT-0500 (Eastern Standard Time)", -300, 1797001200000)]
    [InlineData("2026-12-11T10:00:00-05:00[America/Toronto]", -300, 1797001200000)]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT+0100 (Central European Standard Time)", 60, 1796979600000)]
    public void ProcessTimestamp_WithANamedOffsetCreatedAtOnAnEntryWithNoTime_StoresTheOffset(
        string createdAt, int offset, long mills)
    {
        var entry = new Entry { Sgv = 120, CreatedAt = createdAt };

        _service.ProcessTimestamp(entry);

        entry.UtcOffset.Should().Be(offset);
        entry.Mills.Should().Be(mills);
    }

    [Theory]
    [InlineData("Thu Dec 11 2026 10:00:00 GMT-0500 (Eastern Standard Time)")]
    [InlineData("2026-12-11T10:00:00-05:00[America/Toronto]")]
    [InlineData("2026-12-11T10:00:00-05:00[America/New_York]")]
    public void ProcessTimestamp_WithANegativeOffsetCreatedAtOnAnActivityWithMills_OverridesTheMillsAndStoresTheOffset(
        string createdAt)
    {
        var activity = new Activity { Mills = Now.AddHours(-3).ToUnixTimeMilliseconds(), CreatedAt = createdAt };

        _service.ProcessTimestamp(activity);

        activity.Mills.Should().Be(new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
        activity.UtcOffset.Should().Be(-300);
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableCreatedAtOnAHealthRecordWithATime_KeepsTheTime()
    {
        var past = Now.AddHours(-3).ToUnixTimeMilliseconds();
        var reading = new HeartRate { Mills = past, Bpm = 60, CreatedAt = "garbage" };

        _service.ProcessDocuments([reading]).Should().ContainSingle()
            .Which.Mills.Should().Be(past);
    }

    [Fact]
    public void ProcessTimestamp_WithAParseableCreatedAtOnAnEntryWithNoTime_TakesCreatedAt()
    {
        var entry = new Entry { Sgv = 120, CreatedAt = "2026-10-20T10:00:00+05:00" };

        _service.ProcessTimestamp(entry);

        entry.Mills.Should().Be(new DateTimeOffset(2026, 10, 20, 5, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
        entry.UtcOffset.Should().Be(300);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("not a timestamp")]
    public void ProcessTimestamp_WithAnUnparseableCreatedAtOnATreatmentWithMills_KeepsTheTime(string createdAt)
    {
        var past = Now.AddHours(-3).ToUnixTimeMilliseconds();
        var treatment = new Treatment { Mills = past, CreatedAt = createdAt };

        _service.ProcessTimestamp(treatment);

        treatment.Mills.Should().Be(past);
        treatment.CreatedAt.Should().Be("2026-10-20T09:34:56.789Z");
        treatment.UtcOffset.Should().Be(0);
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableCreatedAtOnATreatmentWithADate_KeepsTheTime()
    {
        var past = Now.AddHours(-3).ToUnixTimeMilliseconds();
        var treatment = new Treatment { Date = past, CreatedAt = "garbage" };

        _service.ProcessTimestamp(treatment);

        treatment.Mills.Should().Be(past);
        treatment.CreatedAt.Should().Be("2026-10-20T09:34:56.789Z");
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableCreatedAtOnATreatmentWithNoTime_DatesItNow()
    {
        var treatment = new Treatment { CreatedAt = "garbage" };

        _service.ProcessTimestamp(treatment);

        treatment.Mills.Should().Be(Now.ToUnixTimeMilliseconds());
        treatment.CreatedAt.Should().Be("2026-10-20T12:34:56.789Z");
    }

    [Fact]
    public void ProcessTimestamp_WithAParseableCreatedAtOnATreatment_StillTakesCreatedAt()
    {
        var treatment = new Treatment { CreatedAt = "2026-10-20T10:00:00+05:00" };

        _service.ProcessTimestamp(treatment);

        treatment.Mills.Should().Be(new DateTimeOffset(2026, 10, 20, 5, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
        treatment.UtcOffset.Should().Be(300);
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableCreatedAtOnAnActivityWithMills_KeepsTheTime()
    {
        var past = Now.AddHours(-3).ToUnixTimeMilliseconds();
        var activity = new Activity { Mills = past, CreatedAt = "garbage" };

        _service.ProcessTimestamp(activity);

        activity.Mills.Should().Be(past);
        activity.CreatedAt.Should().Be("2026-10-20T09:34:56.789Z");
    }

    [Fact]
    public void ProcessTimestamp_WithAParseableCreatedAtOnAnActivityWithMills_StillTakesCreatedAt()
    {
        var activity = new Activity
        {
            Mills = Now.AddHours(-3).ToUnixTimeMilliseconds(),
            CreatedAt = "2026-10-20T10:00:00+05:00",
        };

        _service.ProcessTimestamp(activity);

        activity.Mills.Should().Be(new DateTimeOffset(2026, 10, 20, 5, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
    }

    [Fact]
    public void ProcessTimestamp_WithAnUnparseableCreatedAtAndATime_WarnsOnce()
    {
        var logger = new Mock<ILogger<DocumentProcessingService>>();
        var service = new DocumentProcessingService(new FakeTimeProvider(Now), logger.Object);

        service.ProcessTimestamp(new Treatment { Mills = Now.AddHours(-3).ToUnixTimeMilliseconds(), CreatedAt = "garbage" });

        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains("garbage")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public void ProcessTimestamp_WhenReadingTheDocumentThrows_DatesItNow()
    {
        var document = new Mock<IProcessableDocument>();
        document.SetupSequence(d => d.CreatedAt)
            .Throws<InvalidOperationException>()
            .Returns((string?)null);

        _service.ProcessTimestamp(document.Object);

        document.VerifySet(d => d.Mills = Now.ToUnixTimeMilliseconds());
        document.VerifySet(d => d.CreatedAt = "2026-10-20T12:34:56.789Z");
        document.VerifySet(d => d.UtcOffset = 0);
    }
}
