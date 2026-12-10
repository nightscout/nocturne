using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Legacy;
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
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("x+1")),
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
