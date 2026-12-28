using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Services.Health;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.API.Services.Realtime;

namespace Nocturne.API.Tests.Services.Health;

/// <summary>
/// Unit tests for ActivityService domain service with WebSocket broadcasting
/// </summary>
public class ActivityServiceTests
{
    private readonly Mock<IStateSpanService> _mockStateSpanService;
    private readonly Mock<ISleepService> _mockSleepService;
    private readonly Mock<IDocumentProcessingService> _mockDocumentProcessingService;
    private readonly Mock<ISignalRBroadcastService> _mockSignalRBroadcastService;
    private readonly Mock<IActivityDecomposer> _mockActivityDecomposer;
    private readonly Mock<IHeartRateService> _mockHeartRateService;
    private readonly Mock<IStepCountService> _mockStepCountService;
    private readonly Mock<ILogger<ActivityService>> _mockLogger;
    private readonly ActivityService _activityService;

    private static readonly Nocturne.API.Services.V4.ActivityDecomposer Classifier = new(
        Mock.Of<Nocturne.Core.Contracts.Repositories.IActivityRecordRepository>(),
        Mock.Of<Nocturne.Core.Contracts.Repositories.IStateSpanRepository>(),
        Mock.Of<ISleepService>(),
        Mock.Of<Nocturne.Core.Contracts.Repositories.IDecomposedActivityKeys>(),
        TimeProvider.System,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<Nocturne.API.Services.V4.ActivityDecomposer>.Instance);

    public ActivityServiceTests()
    {
        _mockStateSpanService = new Mock<IStateSpanService>();
        _mockSleepService = new Mock<ISleepService>();
        _mockDocumentProcessingService = new Mock<IDocumentProcessingService>();
        _mockSignalRBroadcastService = new Mock<ISignalRBroadcastService>();
        _mockActivityDecomposer = new Mock<IActivityDecomposer>();
        _mockHeartRateService = new Mock<IHeartRateService>();
        _mockStepCountService = new Mock<IStepCountService>();
        _mockLogger = new Mock<ILogger<ActivityService>>();

        // Default: return empty lists for heart rate, step count, and sleep
        _mockHeartRateService
            .Setup(s => s.GetHeartRatesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<HeartRate>());
        _mockStepCountService
            .Setup(s => s.GetStepCountsAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<StepCount>());
        _mockHeartRateService
            .Setup(s => s.GetStoredHeartRatesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<HeartRate>());
        _mockStepCountService
            .Setup(s => s.GetStoredStepCountsAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<StepCount>());
        _mockSleepService
            .Setup(s => s.GetSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(),
                It.IsAny<SleepSource?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<SleepSession>());
        _mockSleepService
            .Setup(s => s.CountSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(),
                It.IsAny<SleepSource?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns((IEnumerable<Activity> a) => a);
        _mockActivityDecomposer
            .Setup(d => d.Classify(It.IsAny<Activity>()))
            .Returns((Activity a) => Classifier.Classify(a));
        _mockActivityDecomposer.OutsideAPull();

        _activityService = new ActivityService(
            _mockStateSpanService.Object,
            _mockSleepService.Object,
            _mockDocumentProcessingService.Object,
            _mockSignalRBroadcastService.Object,
            Mock.Of<IDataEventSink<Activity>>(),
            _mockActivityDecomposer.Object,
            _mockHeartRateService.Object,
            _mockStepCountService.Object,
            _mockLogger.Object
        );
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("bpm")]
    [InlineData("metric")]
    public async Task UpdateActivityAsync_SensorBodyWithSleepType_NeverUpsertsASleepSession(string sensorKey)
    {
        var service = new ActivityService(
            _mockStateSpanService.Object,
            _mockSleepService.Object,
            _mockDocumentProcessingService.Object,
            _mockSignalRBroadcastService.Object,
            Mock.Of<IDataEventSink<Activity>>(),
            Classifier,
            _mockHeartRateService.Object,
            _mockStepCountService.Object,
            _mockLogger.Object);
        var activity = new Activity
        {
            Type = "sleep",
            AdditionalProperties = new Dictionary<string, object> { [sensorKey] = 60 },
        };

        await service.UpdateActivityAsync("abc", activity, WriteOrigin.Live, CancellationToken.None);

        _mockSleepService.Verify(
            s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetActivitiesAsync_WithoutParameters_ReturnsAllActivities()
    {
        // Arrange
        var expectedActivities = new List<Activity>
        {
            new Activity
            {
                Id = "1",
                Type = "exercise",
                Description = "Running",
                Duration = 30,
                Mills = 1234567890,
            },
            new Activity
            {
                Id = "2",
                Type = "meal",
                Description = "Breakfast",
                Duration = 15,
                Mills = 1234567880,
            },
        };

        _mockStateSpanService
            .Setup(x =>
                x.GetActivitiesAsync(10, 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>())
            )
            .ReturnsAsync(expectedActivities);

        // Act
        var result = await _activityService.GetActivitiesAsync(
            cancellationToken: CancellationToken.None
        );

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Count());
        Assert.Equal(expectedActivities, result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetActivitiesAsync_WithParameters_ReturnsFilteredActivities()
    {
        // Arrange
        var find = "{\"type\":\"exercise\"}";
        var count = 5;
        var skip = 0;
        var expectedActivities = new List<Activity>
        {
            new Activity
            {
                Id = "1",
                Type = "exercise",
                Description = "Running",
                Duration = 30,
                Mills = 1234567890,
            },
        };

        _mockStateSpanService
            .Setup(x =>
                x.GetActivitiesAsync(
                    It.IsAny<int>(),
                    It.IsAny<int>(),
                    It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(expectedActivities);

        // Act
        var result = await _activityService.GetActivitiesAsync(
            find,
            count,
            skip,
            null, null, CancellationToken.None
        );

        // Assert
        Assert.NotNull(result);
        Assert.Single(result);
        Assert.Equal(expectedActivities.First().Id, result.First().Id);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetActivitiesAsync_WithException_ThrowsException()
    {
        // Arrange
        _mockStateSpanService
            .Setup(x =>
                x.GetActivitiesAsync(
                    It.IsAny<int>(),
                    It.IsAny<int>(),
                    It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()
                )
            )
            .ThrowsAsync(new Exception("Database error"));

        // Act & Assert
        await Assert.ThrowsAsync<Exception>(() =>
            _activityService.GetActivitiesAsync(cancellationToken: CancellationToken.None)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetStoredActivitiesAsync_WithValidId_ReturnsActivity()
    {
        // Arrange
        var activityId = "60a1b2c3d4e5f6789012345";
        var expectedActivity = new Activity
        {
            Id = activityId,
            Type = "exercise",
            Description = "Running",
            Duration = 30,
            Mills = 1234567890,
        };

        _mockStateSpanService
            .Setup(x => x.GetActivityByIdAsync(activityId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedActivity);

        // Act
        var result = await _activityService.GetStoredActivitiesAsync(
            activityId,
            CancellationToken.None
        );

        // Assert
        result.Select(a => a.Id).Should().Equal(activityId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetStoredActivitiesAsync_WithInvalidId_ReturnsNothing()
    {
        // Arrange
        var activityId = "invalidid";

        _mockStateSpanService
            .Setup(x => x.GetActivityByIdAsync(activityId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Activity?)null);

        // Act
        var result = await _activityService.GetStoredActivitiesAsync(
            activityId,
            CancellationToken.None
        );

        // Assert
        result.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task GetStoredActivitiesAsync_WithException_ThrowsException()
    {
        // Arrange
        var activityId = "test-id";

        _mockStateSpanService
            .Setup(x => x.GetActivityByIdAsync(activityId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Database error"));

        // Act & Assert
        await Assert.ThrowsAsync<Exception>(() =>
            _activityService.GetStoredActivitiesAsync(activityId, CancellationToken.None)
        );
    }

    private void StoresExcept(Activity[] stored, Activity refused) => _mockStateSpanService
        .Setup(x => x.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(new BulkWrite<Activity>(stored, 0) { Rejected = [new(0, refused, "refused")] });

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_WithOneRefused_AnswersAndAnnouncesTheRest()
    {
        var refused = new Activity { Id = "hidden", Type = "exercise", Mills = 1 };
        var stored = new Activity { Id = "new", Type = "exercise", Mills = 2 };
        StoresExcept([stored], refused);

        var result = await _activityService.CreateActivitiesAsync([refused, stored], WriteOrigin.Live);

        Assert.Same(stored, Assert.Single(result));
        _mockSignalRBroadcastService.Verify(x => x.BroadcastStorageCreateAsync("activity", It.IsAny<object>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_WithEveryOneDeletedByTheUser_AnswersNoneAndIsNotRefused()
    {
        _mockStateSpanService
            .Setup(x => x.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWrite<Activity>([], 1));

        Assert.Empty(await _activityService.CreateActivitiesAsync([new Activity { Id = "deleted", Type = "exercise", Mills = 1 }], WriteOrigin.Live));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_WithEveryOneRefused_AnswersTheRefusal()
    {
        var refused = new Activity { Id = "hidden", Type = "exercise", Mills = 1 };
        StoresExcept([], refused);

        await Assert.ThrowsAsync<HistoryClampRefusalException>(
            () => _activityService.CreateActivitiesAsync([refused], WriteOrigin.Live));
        _mockSignalRBroadcastService.Verify(x => x.BroadcastStorageCreateAsync("activity", It.IsAny<object>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task CreateActivitiesAsync_WithValidActivities_ReturnsCreatedActivitiesAndBroadcasts()
    {
        // Arrange
        var activities = new List<Activity>
        {
            new Activity
            {
                Type = "exercise",
                Description = "Running",
                Duration = 30,
                Mills = 1234567890,
            },
            new Activity
            {
                Type = "meal",
                Description = "Breakfast",
                Duration = 15,
                Mills = 1234567880,
            },
        };

        var processedActivities = activities
            .Select(a => new Activity
            {
                Id = Guid.NewGuid().ToString(),
                Type = a.Type,
                Description = a.Description,
                Duration = a.Duration,
                Mills = a.Mills,
            })
            .ToList();

        var createdActivities = processedActivities.ToList();

        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns(processedActivities);

        _mockStateSpanService
            .Setup(x =>
                x.CreateActivitiesAsync(
                    It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(new BulkWrite<Activity>(createdActivities, 0));

        // Act
        var result = await _activityService.CreateActivitiesAsync(
            activities,
            WriteOrigin.Live,
            CancellationToken.None
        );

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Count());
        _mockDocumentProcessingService.Verify(
            x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()),
            Times.Once
        );
        _mockStateSpanService.Verify(
            x =>
                x.CreateActivitiesAsync(
                    It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(),
                    It.IsAny<CancellationToken>()
                ),
            Times.Once
        );
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageCreateAsync("activity", It.IsAny<object>()),
            Times.Once
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task CreateActivitiesAsync_WithException_ThrowsException()
    {
        // Arrange
        var activities = new List<Activity>
        {
            new Activity
            {
                Type = "exercise",
                Description = "Running",
                Duration = 30,
                Mills = 1234567890,
            },
        };

        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Throws(new Exception("Processing error"));

        // Act & Assert
        await Assert.ThrowsAsync<Exception>(() =>
            _activityService.CreateActivitiesAsync(activities, WriteOrigin.Live, CancellationToken.None)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_DecompositionFails_ThrowsWithoutStoringOrBroadcasting()
    {
        var activities = new List<Activity>
        {
            new() { Type = "hr-bpm", Mills = 1_780_000_000_123, AdditionalProperties = new() { ["bpm"] = 72 } },
            new() { Type = "exercise", Mills = 1_780_000_000_000 },
        };
        var failure = new InvalidOperationException("decomposition failed");
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns((IEnumerable<Activity> docs) => docs);
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var act = () => _activityService.CreateActivitiesAsync(activities, WriteOrigin.Live, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        _mockStateSpanService.Verify(
            x => x.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageCreateAsync(It.IsAny<string>(), It.IsAny<object>()),
            Times.Never);
        _mockLogger.Verify(
            l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                failure,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_SleepWriteFails_ThrowsWithoutStoringOrBroadcasting()
    {
        var activities = new List<Activity>
        {
            new() { Id = "5f0c0c0c0c0c0c0c0c0c0c01", Type = "sleep", Mills = 1_780_000_000_000, Duration = 420 },
            new() { Type = "exercise", Mills = 1_780_000_000_000 },
        };
        var failure = new InvalidOperationException("sleep write failed");
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns((IEnumerable<Activity> docs) => docs);
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var act = () => _activityService.CreateActivitiesAsync(activities, WriteOrigin.Live, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        _mockStateSpanService.Verify(
            x => x.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageCreateAsync(It.IsAny<string>(), It.IsAny<object>()),
            Times.Never);
        _mockLogger.Verify(
            l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                failure,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_ClientTimestamp_OutranksCreatedAtThroughDocumentProcessing()
    {
        var activities = System.Text.Json.JsonSerializer.Deserialize<List<Activity>>(
            """
            [
              {"type":"steps-total","timeStamp":1780000000123,"created_at":"2026-05-28T20:26:40Z","steps":400},
              {"type":"hr-bpm","timestamp":1780000060456,"bpm":61},
              {"type":"hr-bpm","created_at":"2026-05-28T20:28:40Z","bpm":62}
            ]
            """)!;
        var decomposed = new List<Activity>();
        _mockActivityDecomposer.Setup(d => d.Classify(It.IsAny<Activity>())).Returns(ActivityDestination.HeartRate);
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<Activity>, WriteOrigin, CancellationToken>((a, _, _) => decomposed.AddRange(a))
            .ReturnsAsync((IReadOnlyList<Activity> batch, WriteOrigin _, CancellationToken _) => Decomposed(batch));
        var service = new ActivityService(
            _mockStateSpanService.Object,
            _mockSleepService.Object,
            new Nocturne.API.Services.Legacy.DocumentProcessingService(
                TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<
                    Nocturne.API.Services.Legacy.DocumentProcessingService>.Instance),
            _mockSignalRBroadcastService.Object,
            Mock.Of<IDataEventSink<Activity>>(),
            _mockActivityDecomposer.Object,
            _mockHeartRateService.Object,
            _mockStepCountService.Object,
            _mockLogger.Object
        );

        await service.CreateActivitiesAsync(activities, WriteOrigin.Live, CancellationToken.None);

        decomposed.Select(a => (a.Mills, a.CreatedAt, a.UtcOffset)).Should().Equal(
            (1_780_000_000_123L, "2026-05-28T20:26:40.123Z", (int?)0),
            (1_780_000_060_456L, "2026-05-28T20:27:40.456Z", (int?)0),
            (1_780_000_120_000L, "2026-05-28T20:28:40.000Z", (int?)0));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task UpdateActivityAsync_WithValidActivity_ReturnsUpdatedActivityAndBroadcasts()
    {
        // Arrange
        var activityId = "60a1b2c3d4e5f6789012345";
        var activity = new Activity
        {
            Id = activityId,
            Type = "exercise",
            Description = "Running",
            Duration = 30,
            Mills = 1234567890,
        };
        var updatedActivity = new Activity
        {
            Id = activityId,
            Type = "exercise",
            Description = "Jogging",
            Duration = 45,
            Mills = 1234567890,
        };

        _mockStateSpanService
            .Setup(x => x.UpdateActivityAsync(activityId, activity, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(updatedActivity);

        // Act
        var result = await _activityService.UpdateActivityAsync(
            activityId,
            activity, WriteOrigin.Live,
            CancellationToken.None
        );

        // Assert
        Assert.NotNull(result);
        Assert.Equal(activityId, result.Id);
        Assert.Equal("Jogging", result.Description);
        Assert.Equal(45, result.Duration);
        _mockStateSpanService.Verify(
            x => x.UpdateActivityAsync(activityId, activity, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageUpdateAsync("activity", It.IsAny<object>()),
            Times.Once
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateActivityAsync_SanitisesAndHonoursTheClientTimestamp_AsCreateDoes()
    {
        const string activityId = "507f1f77bcf86cd799439011";
        var activity = System.Text.Json.JsonSerializer.Deserialize<Activity>(
            """
            {"_id":"507f1f77bcf86cd799439011","type":"exercise","timestamp":1780000000123,
             "created_at":"2026-05-28T20:26:40Z","notes":"<script>alert(1)</script>ran"}
            """)!;
        Activity? stored = null;
        _mockStateSpanService
            .Setup(x => x.UpdateActivityAsync(activityId, It.IsAny<Activity>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<string, Activity, WriteOrigin, CancellationToken>((_, a, _, _) => stored = a)
            .ReturnsAsync((string _, Activity a, WriteOrigin _, CancellationToken _) => a);
        var service = new ActivityService(
            _mockStateSpanService.Object,
            _mockSleepService.Object,
            new Nocturne.API.Services.Legacy.DocumentProcessingService(
                TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<
                    Nocturne.API.Services.Legacy.DocumentProcessingService>.Instance),
            _mockSignalRBroadcastService.Object,
            Mock.Of<IDataEventSink<Activity>>(),
            _mockActivityDecomposer.Object,
            _mockHeartRateService.Object,
            _mockStepCountService.Object,
            _mockLogger.Object
        );

        await service.UpdateActivityAsync(activityId, activity, WriteOrigin.Live, CancellationToken.None);

        stored.Should().NotBeNull();
        stored!.Notes.Should().NotContain("<script").And.Contain("ran");
        (stored.Mills, stored.CreatedAt).Should().Be((1_780_000_000_123L, "2026-05-28T20:26:40.123Z"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task UpdateActivityAsync_WithInvalidId_ReturnsNullAndDoesNotBroadcast()
    {
        // Arrange
        var activityId = "invalidid";
        var activity = new Activity
        {
            Type = "exercise",
            Description = "Running",
            Duration = 30,
            Mills = 1234567890,
        };

        _mockStateSpanService
            .Setup(x => x.UpdateActivityAsync(activityId, activity, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Activity?)null);

        // Act
        var result = await _activityService.UpdateActivityAsync(
            activityId,
            activity, WriteOrigin.Live,
            CancellationToken.None
        );

        // Assert
        Assert.Null(result);
        _mockStateSpanService.Verify(
            x => x.UpdateActivityAsync(activityId, activity, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageUpdateAsync("activity", It.IsAny<object>()),
            Times.Never
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task UpdateActivityAsync_WithException_ThrowsException()
    {
        // Arrange
        var activityId = "test-id";
        var activity = new Activity
        {
            Type = "exercise",
            Description = "Running",
            Duration = 30,
            Mills = 1234567890,
        };

        _mockStateSpanService
            .Setup(x => x.UpdateActivityAsync(activityId, activity, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Database error"));

        // Act & Assert
        await Assert.ThrowsAsync<Exception>(() =>
            _activityService.UpdateActivityAsync(activityId, activity, WriteOrigin.Live, CancellationToken.None)
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task DeleteActivityAsync_WithValidId_ReturnsTrueAndBroadcasts()
    {
        // Arrange
        var activityId = "60a1b2c3d4e5f6789012345";
        StoreStateSpan(activityId);
        _mockStateSpanService
            .Setup(x => x.DeleteActivityAsync(activityId, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)[activityId]);

        // Act
        var result = await _activityService.DeleteActivityAsync(activityId, WriteOrigin.Live, CancellationToken.None);

        // Assert
        Assert.True(result);
        _mockStateSpanService.Verify(
            x => x.DeleteActivityAsync(activityId, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageDeleteAsync("activity", It.IsAny<object>()),
            Times.Once
        );
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("60a1b2c3d4e5f67890123456")]
    [InlineData("0195f3a2-7c4e-7b8a-9d1e-2f3a4b5c6d7e")]
    public async Task DeleteActivityAsync_OfAHeartRateOnly_DeletesItByMongoIdOrGuid(string activityId)
    {
        _mockHeartRateService
            .Setup(x => x.GetHeartRateByIdAsync(activityId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeartRate { Id = activityId, Mills = 1, Bpm = 60 });
        _mockHeartRateService
            .Setup(x => x.DeleteHeartRateAsync(activityId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _activityService.DeleteActivityAsync(activityId, WriteOrigin.Live, CancellationToken.None);

        Assert.True(result);
        _mockHeartRateService.Verify(
            x => x.DeleteHeartRateAsync(activityId, It.IsAny<CancellationToken>()), Times.Once);
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageDeleteAsync("activity", It.Is<StorageDeleteEvent>(e => e.Identifier == activityId)),
            Times.Once
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteActivityAsync_OfAStepCountAddressedByItsGuid_DeletesIt()
    {
        var activityId = "0195f3a2-7c4e-7b8a-9d1e-2f3a4b5c6d7e";
        _mockStepCountService
            .Setup(x => x.GetStepCountByIdAsync(activityId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StepCount { Id = activityId, Mills = 1, Metric = 400 });
        _mockStepCountService
            .Setup(x => x.DeleteStepCountAsync(activityId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        (await _activityService.DeleteActivityAsync(activityId, WriteOrigin.Live, CancellationToken.None)).Should().BeTrue();

        _mockStepCountService.Verify(
            x => x.DeleteStepCountAsync(activityId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteActivityAsync_OfAManualSleepSessionAddressedByItsClientId_DeletesIt()
    {
        const string clientId = "60a1b2c3d4e5f67890123456";
        var sessionId = Guid.CreateVersion7();
        _mockSleepService
            .Setup(s => s.GetSessionBySourceRecordAsync(SleepSource.Manual, clientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredSleepSession(sessionId, clientId));
        _mockSleepService
            .Setup(s => s.DeleteSessionAsync(sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        (await _activityService.DeleteActivityAsync(clientId, WriteOrigin.Live, CancellationToken.None)).Should().BeTrue();

        _mockSleepService.Verify(s => s.DeleteSessionAsync(sessionId, It.IsAny<CancellationToken>()), Times.Once);
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageDeleteAsync(
                "activity", It.Is<StorageDeleteEvent>(e => e.Identifier == sessionId.ToString())),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteActivityAsync_OfAGuidNamingASleepSessionAndAStateSpan_DeletesBoth()
    {
        var sessionId = Guid.CreateVersion7();
        var id = sessionId.ToString();
        StoreStateSpan(id);
        _mockStateSpanService
            .Setup(x => x.DeleteActivityAsync(id, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)[id]);
        _mockSleepService
            .Setup(s => s.GetSessionByIdAsync(sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredSleepSession(sessionId, originalId: null));
        _mockSleepService
            .Setup(s => s.DeleteSessionAsync(sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        (await _activityService.DeleteActivityAsync(id, WriteOrigin.Live, CancellationToken.None)).Should().BeTrue();

        _mockSleepService.Verify(s => s.DeleteSessionAsync(sessionId, It.IsAny<CancellationToken>()), Times.Once);
        _mockStateSpanService.Verify(x => x.DeleteActivityAsync(id, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteActivityAsync_WhenALaterStorageFails_StillBroadcastsTheCommittedDelete()
    {
        const string id = "60a1b2c3d4e5f67890123456";
        var failure = new InvalidOperationException("heart rate delete failed");
        StoreStateSpan(id);
        _mockStateSpanService
            .Setup(x => x.DeleteActivityAsync(id, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)[id]);
        _mockHeartRateService
            .Setup(x => x.GetHeartRateByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeartRate { Id = id, Mills = 1, Bpm = 60 });
        _mockHeartRateService
            .Setup(x => x.DeleteHeartRateAsync(id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var delete = () => _activityService.DeleteActivityAsync(id, WriteOrigin.Live, CancellationToken.None);

        (await delete.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageDeleteAsync("activity", It.Is<StorageDeleteEvent>(e => e.Identifier == id)),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task DeleteActivityAsync_WithInvalidId_ReturnsFalseAndDoesNotBroadcast()
    {
        var result = await _activityService.DeleteActivityAsync("invalidid", WriteOrigin.Live, CancellationToken.None);

        Assert.False(result);
        _mockStateSpanService.Verify(
            x => x.DeleteActivityAsync(It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageDeleteAsync("activity", It.IsAny<object>()),
            Times.Never
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DeleteActivityAsync_BroadcastsEveryCopyDeletedWithIt()
    {
        var activityId = "60a1b2c3d4e5f6789012345";
        StoreStateSpan(activityId);
        _mockStateSpanService
            .Setup(x => x.DeleteActivityAsync(activityId, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)[activityId, "copy-from-another-source"]);

        (await _activityService.DeleteActivityAsync(activityId, WriteOrigin.Live, CancellationToken.None)).Should().BeTrue();

        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageDeleteAsync("activity", It.Is<StorageDeleteEvent>(e => e.Identifier == activityId)),
            Times.Once);
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageDeleteAsync(
                "activity", It.Is<StorageDeleteEvent>(e => e.Identifier == "copy-from-another-source")),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public async Task DeleteActivityAsync_WithException_ThrowsException()
    {
        // Arrange
        var activityId = "test-id";
        StoreStateSpan(activityId);
        _mockStateSpanService
            .Setup(x => x.DeleteActivityAsync(activityId, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Database error"));

        // Act & Assert
        await Assert.ThrowsAsync<Exception>(() =>
            _activityService.DeleteActivityAsync(activityId, WriteOrigin.Live, CancellationToken.None)
        );
    }

    private void StoreStateSpan(string id) =>
        _mockStateSpanService
            .Setup(x => x.GetActivityByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Activity { Id = id, Type = "exercise", Mills = 1 });

    private static SleepSession StoredSleepSession(Guid id, string? originalId) => new()
    {
        Id = id.ToString(),
        Source = SleepSource.Manual,
        OriginalId = originalId,
        StartTime = new DateTime(2026, 6, 1, 22, 0, 0, DateTimeKind.Utc),
        EndTime = new DateTime(2026, 6, 2, 6, 0, 0, DateTimeKind.Utc),
    };

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public void Constructor_WithNullStateSpanService_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ActivityService(
                null!,
                _mockSleepService.Object,
                _mockDocumentProcessingService.Object,
                _mockSignalRBroadcastService.Object,
                Mock.Of<IDataEventSink<Activity>>(),
                _mockActivityDecomposer.Object,
                _mockHeartRateService.Object,
                _mockStepCountService.Object,
                _mockLogger.Object
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public void Constructor_WithNullDocumentProcessingService_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ActivityService(
                _mockStateSpanService.Object,
                _mockSleepService.Object,
                null!,
                _mockSignalRBroadcastService.Object,
                Mock.Of<IDataEventSink<Activity>>(),
                _mockActivityDecomposer.Object,
                _mockHeartRateService.Object,
                _mockStepCountService.Object,
                _mockLogger.Object
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public void Constructor_WithNullSignalRBroadcastService_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ActivityService(
                _mockStateSpanService.Object,
                _mockSleepService.Object,
                _mockDocumentProcessingService.Object,
                null!,
                Mock.Of<IDataEventSink<Activity>>(),
                _mockActivityDecomposer.Object,
                _mockHeartRateService.Object,
                _mockStepCountService.Object,
                _mockLogger.Object
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_WithNullActivityDecomposer_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ActivityService(
                _mockStateSpanService.Object,
                _mockSleepService.Object,
                _mockDocumentProcessingService.Object,
                _mockSignalRBroadcastService.Object,
                Mock.Of<IDataEventSink<Activity>>(),
                null!,
                _mockHeartRateService.Object,
                _mockStepCountService.Object,
                _mockLogger.Object
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_WithNullHeartRateService_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ActivityService(
                _mockStateSpanService.Object,
                _mockSleepService.Object,
                _mockDocumentProcessingService.Object,
                _mockSignalRBroadcastService.Object,
                Mock.Of<IDataEventSink<Activity>>(),
                _mockActivityDecomposer.Object,
                null!,
                _mockStepCountService.Object,
                _mockLogger.Object
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_WithNullStepCountService_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ActivityService(
                _mockStateSpanService.Object,
                _mockSleepService.Object,
                _mockDocumentProcessingService.Object,
                _mockSignalRBroadcastService.Object,
                Mock.Of<IDataEventSink<Activity>>(),
                _mockActivityDecomposer.Object,
                _mockHeartRateService.Object,
                null!,
                _mockLogger.Object
            )
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Category", "Parity")]
    public void Constructor_WithNullLogger_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ActivityService(
                _mockStateSpanService.Object,
                _mockSleepService.Object,
                _mockDocumentProcessingService.Object,
                _mockSignalRBroadcastService.Object,
                Mock.Of<IDataEventSink<Activity>>(),
                _mockActivityDecomposer.Object,
                _mockHeartRateService.Object,
                _mockStepCountService.Object,
                null!
            )
        );
    }

    private static IEnumerable<Activity> StartedBy(IEnumerable<Activity> stored, DateTime? to) =>
        stored.Where(activity => to is null || activity.Mills <= to.Value.ToMills());

    private static IEnumerable<HeartRate> StartedBy(IEnumerable<HeartRate> stored, DateTime? to) =>
        stored.Where(rate => to is null || rate.Timestamp <= to);

    private static IEnumerable<StepCount> StartedBy(IEnumerable<StepCount> stored, DateTime? to) =>
        stored.Where(steps => to is null || steps.Timestamp <= to);

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountActivitiesAsync_SumsAllDecomposedSources()
    {
        // Arrange
        var stateSpanActivities = new List<Activity>
        {
            new() { Id = "1", Mills = 1000 },
            new() { Id = "2", Mills = 2000 },
        };
        var heartRates = new List<HeartRate>
        {
            new() { Id = Guid.NewGuid().ToString(), Mills = 1000 },
        };
        var stepCounts = new List<StepCount>
        {
            new() { Id = Guid.NewGuid().ToString(), Mills = 1000 },
            new() { Id = Guid.NewGuid().ToString(), Mills = 1000 },
            new() { Id = Guid.NewGuid().ToString(), Mills = 1000 },
        };

        _mockStateSpanService
            .Setup(s => s.GetActivitiesAsync(
                It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, int _, DateTime? _, DateTime? to, CancellationToken _) => StartedBy(stateSpanActivities, to));
        _mockHeartRateService
            .Setup(s => s.GetStoredHeartRatesAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, int _, DateTime? _, DateTime? to, CancellationToken _) => StartedBy(heartRates, to));
        _mockStepCountService
            .Setup(s => s.GetStoredStepCountsAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, int _, DateTime? _, DateTime? to, CancellationToken _) => StartedBy(stepCounts, to));

        // Act
        var count = await _activityService.CountActivitiesAsync(cancellationToken: CancellationToken.None);

        // Assert
        Assert.Equal(6, count);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountActivitiesByCategoryAsync_KeysEachSourceByItsReadScope()
    {
        _mockStateSpanService
            .Setup(s => s.GetActivitiesAsync(
                It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, int _, DateTime? _, DateTime? to, CancellationToken _) => StartedBy([new Activity { Id = "1", Mills = 1000 }], to));
        _mockHeartRateService
            .Setup(s => s.GetHeartRatesAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, int _, DateTime? _, DateTime? to, CancellationToken _) => StartedBy([new HeartRate { Mills = 1000 }, new HeartRate { Mills = 1000 }], to));
        _mockStepCountService
            .Setup(s => s.GetStepCountsAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, int _, DateTime? _, DateTime? to, CancellationToken _) => StartedBy([new StepCount { Mills = 1000 }, new StepCount { Mills = 1000 }, new StepCount { Mills = 1000 }], to));
        _mockSleepService
            .Setup(s => s.CountSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(),
                It.IsAny<SleepSource?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(4);

        var counts = await _activityService.CountActivitiesByCategoryAsync(
            AllCategories, cancellationToken: CancellationToken.None);

        counts.Should().BeEquivalentTo(new Dictionary<string, long>
        {
            [Scope.TreatmentsRead] = 1,
            [Scope.HeartRateRead] = 2,
            [Scope.StepCountRead] = 3,
            [Scope.SleepRead] = 4,
        });
    }

    /// <summary>
    /// Each source is read in full to be counted, so a category nobody asked for must not
    /// be fetched at all.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountActivitiesByCategoryAsync_DoesNotQueryASourceItWasNotAskedFor()
    {
        _mockHeartRateService
            .Setup(s => s.GetHeartRatesAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, int _, DateTime? _, DateTime? to, CancellationToken _) => StartedBy([new HeartRate { Mills = 1000 }, new HeartRate { Mills = 1000 }], to));

        var counts = await _activityService.CountActivitiesByCategoryAsync(
            new HashSet<string> { Scope.HeartRateRead },
            cancellationToken: CancellationToken.None);

        counts.Should().BeEquivalentTo(new Dictionary<string, long>
        {
            [Scope.HeartRateRead] = 2,
        });
        _mockStateSpanService.Verify(
            s => s.GetActivitiesAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockStepCountService.Verify(
            s => s.GetStepCountsAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockSleepService.Verify(
            s => s.CountSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(),
                It.IsAny<SleepSource?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// The categories the merged read endpoints ask for. Driving the count from the guard's own
    /// list is what keeps a category the endpoints admit from silently going uncounted.
    /// </summary>
    private static readonly IReadOnlySet<string> AllCategories =
        ActivityReadScopeGuard.AdmissionScopes.ToHashSet();

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountActivitiesAsync_WithEmptySources_ReturnsZero()
    {
        // Arrange
        _mockStateSpanService
            .Setup(s => s.GetActivitiesAsync(
                It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<Activity>());
        _mockHeartRateService
            .Setup(s => s.GetStoredHeartRatesAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<HeartRate>());
        _mockStepCountService
            .Setup(s => s.GetStoredStepCountsAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<StepCount>());

        // Act
        var count = await _activityService.CountActivitiesAsync(cancellationToken: CancellationToken.None);

        // Assert
        Assert.Equal(0, count);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_SleepActivity_IsAnsweredAndAnnouncedAsTheSessionItWasStoredAs()
    {
        var activity = new Activity { Id = "abc123", Type = "sleep", Duration = 480, Mills = 1234567890000 };
        var events = new Mock<IDataEventSink<Activity>>();
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns(new List<Activity> { activity });
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Activity> batch, WriteOrigin _, CancellationToken _) => Decomposed(batch));

        var result = (await ServiceWithEvents(events.Object).CreateActivitiesAsync([activity], WriteOrigin.Live, CancellationToken.None)).ToList();

        var stored = result.Should().ContainSingle().Which;
        stored.Should().NotBeSameAs(activity);
        stored.Id.Should().NotBe(activity.Id);
        events.Verify(e => e.OnUpdatedAsync(stored, It.IsAny<CancellationToken>()), Times.Once);
        events.Verify(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockSleepService.Verify(
            s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockStateSpanService.Verify(
            x => x.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>The answer holds the length guessed for a night the writer cannot see, and the store the one it kept.</summary>
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(true, false, 390)]
    [InlineData(true, true, 390)]
    [InlineData(false, false, 480)]
    public async Task ANightAClampedWriterSends_IsAnsweredAsSentAndAnnouncedAsStored(bool clamped, bool create, double announced)
    {
        var sent = new Activity { Id = "5f0c0c0c0c0c0c0c0c0c0c01", Type = "sleep", Mills = 1_780_000_000_000 };
        var start = DateTimeOffset.FromUnixTimeMilliseconds(sent.Mills).UtcDateTime;
        var answered = new SleepSession { Id = Guid.CreateVersion7().ToString(), StartTime = start, EndTime = start.AddHours(8) };
        _mockSleepService.Setup(s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>())).ReturnsAsync(answered);
        var served = new ServedDocumentsDouble { WriterIsClamped = clamped };
        served.Served[answered.Id] = new Activity { Id = answered.Id, Type = "sleep", Mills = sent.Mills, Duration = 390 };
        var events = new Mock<IDataEventSink<Activity>>();
        if (create)
        {
            _mockActivityDecomposer
                .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyList<Activity> batch, WriteOrigin _, CancellationToken _) =>
                {
                    var decomposed = Decomposed(batch);
                    foreach (var night in decomposed.CreatedRecords.Cast<Activity>())
                        (night.Id, night.Duration) = (answered.Id, 480);
                    return decomposed;
                });
        }
        var service = new ActivityService(
            _mockStateSpanService.Object, _mockSleepService.Object, _mockDocumentProcessingService.Object,
            _mockSignalRBroadcastService.Object, events.Object, _mockActivityDecomposer.Object,
            _mockHeartRateService.Object, _mockStepCountService.Object, _mockLogger.Object, served: served.OfARequest());

        var answer = create
            ? (await service.CreateActivitiesAsync([sent], WriteOrigin.Live)).Single()
            : (await service.UpdateActivityAsync(sent.Id, sent, WriteOrigin.Live))!;

        answer.Duration.Should().Be(480);
        events.Verify(e => e.OnUpdatedAsync(It.Is<Activity>(a => a.Id == answered.Id && a.Duration == announced), It.IsAny<CancellationToken>()), Times.Once);
        events.Verify(e => e.OnUpdatedAsync(It.IsAny<Activity>(), It.IsAny<CancellationToken>()), Times.Once);
        var broadcast = _mockSignalRBroadcastService.Invocations.Should().ContainSingle(i => i.Method.Name.StartsWith("BroadcastStorage")).Subject;
        System.Text.Json.JsonSerializer.Serialize(broadcast.Arguments[1]).Should().Contain($"\"duration\":{announced}");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(true, 45d)]
    [InlineData(false, null)]
    public async Task ExercisesAClampedWriterSendsAgain_AreAnsweredAsSentAndAnnouncedAsStored(bool clamped, double? announced)
    {
        Activity[] sent =
        [
            .. new[] { "5f0c0c0c0c0c0c0c0c0c0c01", "5f0c0c0c0c0c0c0c0c0c0c02" }
                .Select(id => new Activity { Id = id, Type = "exercise", Mills = 1_780_000_000_000 }),
        ];
        _mockStateSpanService
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWrite<Activity>(sent, 0) { Updated = sent });
        var served = new ServedDocumentsDouble { WriterIsClamped = clamped };
        foreach (var activity in sent)
            served.Served[activity.Id!] = new Activity { Id = activity.Id, Type = "exercise", Mills = activity.Mills, Duration = 45 };
        var events = new Mock<IDataEventSink<Activity>>();
        var service = new ActivityService(
            _mockStateSpanService.Object, _mockSleepService.Object, _mockDocumentProcessingService.Object,
            _mockSignalRBroadcastService.Object, events.Object, _mockActivityDecomposer.Object,
            _mockHeartRateService.Object, _mockStepCountService.Object, _mockLogger.Object, served: served.OfARequest());

        var answer = await service.CreateActivitiesAsync(sent, WriteOrigin.Live);

        answer.Select(a => a.Duration).Should().AllSatisfy(duration => duration.Should().BeNull());
        foreach (var activity in sent)
            events.Verify(e => e.OnUpdatedAsync(
                It.Is<Activity>(a => a.Id == activity.Id && a.Duration == announced), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AnnounceDeletedAsync_BroadcastsEachIdOnceAndTellsTheSinksOnce()
    {
        var events = new Mock<IDataEventSink<Activity>>();

        await ServiceWithEvents(events.Object).AnnounceDeletedAsync(["act-1", "act-2", "act-1"]);

        foreach (var id in new[] { "act-1", "act-2" })
            _mockSignalRBroadcastService.Verify(
                x => x.BroadcastStorageDeleteAsync("activity", It.Is<StorageDeleteEvent>(e => e.Identifier == id)), Times.Once);
        _mockSignalRBroadcastService.Verify(x => x.BroadcastStorageDeleteAsync("activity", It.IsAny<object>()), Times.Exactly(2));
        events.Verify(e => e.OnDeletedAsync(null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("sleep")]
    [InlineData("nap")]
    [InlineData("Sleep")]
    public async Task CreateActivitiesAsync_ExactSleepType_RoutesToTheDecomposer(string type)
    {
        var activity = new Activity { Id = "sleep-1", Type = type, Duration = 480, Mills = 1234567890000 };
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns(new List<Activity> { activity });
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Activity> batch, WriteOrigin _, CancellationToken _) => Decomposed(batch));

        await _activityService.CreateActivitiesAsync(new[] { activity }, WriteOrigin.Live, CancellationToken.None);

        _mockActivityDecomposer.Verify(
            d => d.DecomposeBatchAsync(It.Is<IReadOnlyList<Activity>>(batch => batch.Contains(activity)), WriteOrigin.Live, It.IsAny<CancellationToken>()),
            Times.Once);
        _mockSleepService.Verify(
            s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockStateSpanService.Verify(
            x => x.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// The answer lists the sensor activities as sent, then the stored sleep sessions, then the state
    /// spans; the announcement has the same without what the user deleted or an unchanged re-send, each
    /// sleep session as an update since its store does not say whether it was new.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_AMixedBatch_AnswersAndAnnouncesEachKindInOrder()
    {
        var sleepFirst = new Activity { Id = "5f0c0c0c0c0c0c0c0c0c0c01", Type = "sleep", Mills = 1_780_000_000_000, Duration = 420 };
        var heartRate = new Activity { Id = "5f0c0c0c0c0c0c0c0c0c0c02", Type = "heartrate", Mills = 1_780_000_000_001, AdditionalProperties = new() { ["bpm"] = 60 } };
        var resentSteps = new Activity { Id = "5f0c0c0c0c0c0c0c0c0c0c03", Type = "steps", Mills = 1_780_000_000_002, AdditionalProperties = new() { ["metric"] = 10 } };
        var regular = new Activity { Id = "5f0c0c0c0c0c0c0c0c0c0c04", Type = "exercise", Mills = 1_780_000_000_003 };
        var deletedSleep = new Activity { Id = "5f0c0c0c0c0c0c0c0c0c0c05", Type = "nap", Mills = 1_780_000_000_004 };
        var sleepLast = new Activity { Id = "5f0c0c0c0c0c0c0c0c0c0c06", Type = "sleep", Mills = 1_780_000_000_005, Duration = 60 };
        var heartRateLast = new Activity { Id = "5f0c0c0c0c0c0c0c0c0c0c07", Type = "heartrate", Mills = 1_780_000_000_006, AdditionalProperties = new() { ["bpm"] = 61 } };
        var events = new Mock<IDataEventSink<Activity>>();
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns(new List<Activity> { sleepFirst, heartRate, resentSteps, regular, deletedSleep, sleepLast, heartRateLast });
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Activity> batch, WriteOrigin _, CancellationToken _) =>
                Decomposed(batch, unchanged: resentSteps, deletedByUser: deletedSleep));
        _mockStateSpanService
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Activity> a, WriteOrigin _, CancellationToken _) => [.. a]);
        IReadOnlyList<Activity>? created = null;
        var updated = new List<Activity>();
        events
            .Setup(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Activity> a, CancellationToken _) => created = a);
        events
            .Setup(e => e.OnUpdatedAsync(It.IsAny<Activity>(), It.IsAny<CancellationToken>()))
            .Callback((Activity a, CancellationToken _) => updated.Add(a));

        var result = (await ServiceWithEvents(events.Object).CreateActivitiesAsync(
            [sleepFirst, heartRate, resentSteps, regular, deletedSleep, sleepLast, heartRateLast], WriteOrigin.Live, CancellationToken.None)).ToList();

        result.Take(3).Should().Equal(heartRate, resentSteps, heartRateLast);
        var sleep = result.Skip(3).Take(2).ToList();
        sleep.Select(a => a.Mills).Should().Equal(sleepFirst.Mills, sleepLast.Mills);
        result.Skip(5).Should().Equal(regular);
        created.Should().Equal(heartRate, heartRateLast, regular);
        updated.Should().Equal(sleep);
    }

    /// <summary>
    /// A backfill stores every kind of activity and answers as a live write does, but announces none of
    /// them: no SignalR broadcast and no data event, so no write-back.
    /// </summary>
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(WriteOrigin.Backfill, false)]
    [InlineData(WriteOrigin.Live, true)]
    public async Task CreateActivitiesAsync_AnnouncesOnlyALiveWrite(WriteOrigin origin, bool announced)
    {
        var heartRate = new Activity { Id = "5f0c0c0c0c0c0c0c0c0c0c02", Type = "heartrate", Mills = 1_780_000_000_001, AdditionalProperties = new() { ["bpm"] = 60 } };
        var sleep = new Activity { Id = "5f0c0c0c0c0c0c0c0c0c0c01", Type = "sleep", Mills = 1_780_000_000_000, Duration = 420 };
        var regular = new Activity { Id = "5f0c0c0c0c0c0c0c0c0c0c04", Type = "exercise", Mills = 1_780_000_000_003 };
        var events = new Mock<IDataEventSink<Activity>>();
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns(new List<Activity> { heartRate, sleep, regular });
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), origin, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Activity> batch, WriteOrigin _, CancellationToken _) => Decomposed(batch));
        _mockStateSpanService
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Activity> a, WriteOrigin _, CancellationToken _) => [.. a]);

        var result = (await ServiceWithEvents(events.Object).CreateActivitiesAsync(
            [heartRate, sleep, regular], origin, CancellationToken.None)).ToList();

        result.Should().HaveCount(3);
        _mockActivityDecomposer.Verify(
            d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), origin, It.IsAny<CancellationToken>()), Times.Once);
        _mockStateSpanService.Verify(
            s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
        var times = announced ? Times.Once() : Times.Never();
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageCreateAsync("activity", It.IsAny<object>()), times);
        events.Verify(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<CancellationToken>()), times);
        events.Verify(e => e.OnUpdatedAsync(It.IsAny<Activity>(), It.IsAny<CancellationToken>()), times);
    }

    /// <summary>
    /// The echo of a write-back is answered as stored and not written; a change made upstream since is written,
    /// and kept as what the source holds only once it is stored.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_OfPulledCopies_WritesAllButTheEcho_AndRecordsTheUpstreamEditOnceItIsStored()
    {
        Activity Exercise(string id) => new() { Id = id, Type = "exercise", Mills = 1_780_000_000_003 };
        var (echo, upstreamEdit, unsent) = (Exercise("act-1"), Exercise("act-2"), Exercise("act-3"));
        var steps = new List<string>();
        _mockActivityDecomposer
            .Setup(d => d.PointAtStoredAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Activity, PulledCopy>(ReferenceEqualityComparer.Instance)
            {
                [echo] = PulledCopy.Echo,
                [upstreamEdit] = PulledCopy.UpstreamEdit,
                [unsent] = PulledCopy.Unsent,
            });
        _mockStateSpanService
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Activity> a, WriteOrigin _, CancellationToken _) => [.. a])
            .Callback((IEnumerable<Activity> a, WriteOrigin _, CancellationToken _) => steps.Add($"store {string.Join(",", a.Select(x => x.Id))}"));
        _mockActivityDecomposer
            .Setup(d => d.RecordAppliedAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Activity> a, CancellationToken _) => steps.Add($"applied {string.Join(",", a.Select(x => x.Id))}"))
            .Returns(Task.CompletedTask);

        var result = await _activityService.CreateActivitiesAsync([echo, upstreamEdit, unsent], WriteOrigin.Live, CancellationToken.None);

        result.Should().Equal(echo, upstreamEdit, unsent);
        steps.Should().Equal("store act-2,act-3", "applied act-2");
    }

    /// <summary>
    /// A changed activity is announced as an update, so that write-back edits the copy upstream holds, and an
    /// unchanged one not at all. The broadcast to clients carries the new and the changed alike.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_AnnouncesAChangedActivityAsAnUpdate_AndAnUnchangedOneNotAtAll()
    {
        Activity Exercise(string id) => new() { Id = id, Type = "exercise", Mills = 1_780_000_000_003 };
        var (inserted, changed, unchanged) = (Exercise("act-1"), Exercise("act-2"), Exercise("act-3"));
        var heartRate = new Activity { Id = "hr-1", Type = "heartrate", Mills = 1_780_000_000_001, AdditionalProperties = new() { ["bpm"] = 60 } };
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Activity> batch, WriteOrigin _, CancellationToken _) => Decomposed(batch, updated: heartRate));
        _mockStateSpanService
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWrite<Activity>([inserted, changed, unchanged], 0) { Updated = [changed], Unchanged = [unchanged] });
        var events = new Mock<IDataEventSink<Activity>>();
        var created = new List<Activity>();
        var updated = new List<Activity>();
        events.Setup(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Activity> a, CancellationToken _) => created.AddRange(a));
        events.Setup(e => e.OnUpdatedAsync(It.IsAny<Activity>(), It.IsAny<CancellationToken>()))
            .Callback((Activity a, CancellationToken _) => updated.Add(a));

        await ServiceWithEvents(events.Object).CreateActivitiesAsync(
            [inserted, changed, unchanged, heartRate], WriteOrigin.Live, CancellationToken.None);

        created.Should().Equal(inserted);
        updated.Should().Equal(heartRate, changed);
        _mockSignalRBroadcastService.Verify(x => x.BroadcastStorageCreateAsync(
            "activity", It.Is<object>(o => PayloadText.Of(o, "activity").Contains("count = 3"))), Times.Once);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("restaurant")]
    [InlineData("rest day")]
    [InlineData("snap")]
    public async Task CreateActivitiesAsync_TypeContainingSleepWord_NotRoutedToSleep(string type)
    {
        // Arrange
        var activity = new Activity
        {
            Id = "act-1",
            Type = type,
            Duration = 60,
            Mills = 1234567890000,
        };

        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns(new List<Activity> { activity });
        _mockStateSpanService
            .Setup(x =>
                x.CreateActivitiesAsync(
                    It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync([activity]);

        // Act
        await _activityService.CreateActivitiesAsync(new[] { activity }, WriteOrigin.Live, CancellationToken.None);

        // Assert
        _mockSleepService.Verify(
            s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
        _mockStateSpanService.Verify(
            x => x.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateActivityAsync_IdResolvesToSleepSession_RoutesToSleepService()
    {
        // Arrange
        var sessionId = Guid.NewGuid();
        var existingSession = new SleepSession
        {
            Id = sessionId.ToString(),
            Source = SleepSource.Manual,
            OriginalId = "abc123",
            StartTime = DateTime.UtcNow.AddHours(-8),
            EndTime = DateTime.UtcNow,
        };
        var activity = new Activity
        {
            Id = sessionId.ToString(),
            Type = "sleep",
            Duration = 420,
            Mills = 1234567890000,
        };

        _mockSleepService
            .Setup(s => s.GetSessionByIdAsync(sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(existingSession);

        SleepSession? updatedArg = null;
        _mockSleepService
            .Setup(s => s.UpdateSessionAsync(sessionId, It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, SleepSession, CancellationToken>((_, s, _) => updatedArg = s)
            .ReturnsAsync((Guid _, SleepSession s, CancellationToken _) => s);

        // Act
        var result = await _activityService.UpdateActivityAsync(
            sessionId.ToString(),
            activity, WriteOrigin.Live,
            CancellationToken.None
        );

        // Assert
        Assert.NotNull(result);
        Assert.NotNull(updatedArg);
        _mockStateSpanService.Verify(
            x => x.UpdateActivityAsync(It.IsAny<string>(), It.IsAny<Activity>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageUpdateAsync("activity", It.IsAny<object>()),
            Times.Once
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateActivityAsync_SleepTypeWithNonGuidId_UpsertsByOriginalId()
    {
        // Arrange
        var activityId = "60a1b2c3d4e5f6789012345";
        var activity = new Activity
        {
            Id = activityId,
            Type = "sleep",
            Duration = 480,
            Mills = 1234567890000,
        };

        SleepSession? upsertedSession = null;
        _mockSleepService
            .Setup(s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .Callback<SleepSession, CancellationToken>((s, _) => upsertedSession = s)
            .ReturnsAsync((SleepSession s, CancellationToken _) => s);

        // Act
        var result = await _activityService.UpdateActivityAsync(
            activityId,
            activity, WriteOrigin.Live,
            CancellationToken.None
        );

        // Assert
        Assert.NotNull(result);
        Assert.NotNull(upsertedSession);
        Assert.Equal(activityId, upsertedSession.OriginalId);
        _mockStateSpanService.Verify(
            x => x.UpdateActivityAsync(It.IsAny<string>(), It.IsAny<Activity>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never
        );
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageUpdateAsync("activity", It.IsAny<object>()),
            Times.Once
        );
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateActivityAsync_SleepSessionTheUserDeleted_IsRefusedAndNotBroadcast()
    {
        var activity = new Activity { Id = "60a1b2c3d4e5f67890123456", Type = "sleep", Duration = 480, Mills = 1234567890000 };
        _mockSleepService
            .Setup(s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RecreationBlockedException("sleep session", "original id '60a1b2c3d4e5f67890123456'"));

        var update = () => _activityService.UpdateActivityAsync(activity.Id!, activity, WriteOrigin.Live, CancellationToken.None);

        await update.Should().ThrowAsync<RecreationBlockedException>();
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageUpdateAsync(It.IsAny<string>(), It.IsAny<object>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UpdateActivityAsync_SleepUnderTheIdOfADeletedNight_IsRefusedAndNotStored()
    {
        var activity = new Activity { Id = "60a1b2c3d4e5f67890123456", Type = "sleep", Duration = 480, Mills = 1234567890000 };
        _mockActivityDecomposer.Setup(d => d.IsSleepDeletedByUserAsync(activity.Id, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var update = () => _activityService.UpdateActivityAsync(activity.Id!, activity, WriteOrigin.Live, CancellationToken.None);

        await update.Should().ThrowAsync<RecreationBlockedException>();
        _mockSleepService.Verify(s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_SleepSessionTheUserDeleted_IsNotReturnedOrBroadcast()
    {
        var activity = new Activity { Id = "60a1b2c3d4e5f67890123456", Type = "sleep", Duration = 480, Mills = 1234567890000 };
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns(new List<Activity> { activity });
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Activity> batch, WriteOrigin _, CancellationToken _) =>
                Decomposed(batch, deletedByUser: activity));

        var result = await _activityService.CreateActivitiesAsync([activity], WriteOrigin.Live, CancellationToken.None);

        result.Should().BeEmpty();
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageCreateAsync(It.IsAny<string>(), It.IsAny<object>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_HeartRateTheUserDeleted_IsNotReturnedOrBroadcast()
    {
        var skipped = new Activity { Id = "60a1b2c3d4e5f67890123456", Mills = 1234567890000 };
        var written = new Activity { Id = "60a1b2c3d4e5f67890123457", Mills = 1234567890000 };
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns(new List<Activity> { skipped, written });
        _mockActivityDecomposer.Setup(d => d.Classify(It.IsAny<Activity>())).Returns(ActivityDestination.HeartRate);
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Activity> batch, WriteOrigin _, CancellationToken _) =>
                Decomposed(batch, deletedByUser: skipped));

        var result = await _activityService.CreateActivitiesAsync([skipped, written], WriteOrigin.Live, CancellationToken.None);

        result.Select(a => a.Id).Should().Equal(written.Id);
    }

    /// <summary>
    /// xDrip re-sends its newest reading every sync cycle: the re-send is answered as stored, so the
    /// uploader advances, but nothing changed, so nothing is announced.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateActivitiesAsync_AnUnchangedResend_IsReturnedButNotAnnounced()
    {
        var resent = new Activity { Type = "hr-bpm", Mills = 1234567890000, AdditionalProperties = new() { ["bpm"] = 70 } };
        var events = new Mock<IDataEventSink<Activity>>();
        _mockDocumentProcessingService
            .Setup(x => x.ProcessDocuments(It.IsAny<IEnumerable<Activity>>()))
            .Returns(new List<Activity> { resent });
        _mockActivityDecomposer.Setup(d => d.Classify(It.IsAny<Activity>())).Returns(ActivityDestination.HeartRate);
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Activity> batch, WriteOrigin _, CancellationToken _) => Decomposed(batch, unchanged: resent));

        var result = await ServiceWithEvents(events.Object).CreateActivitiesAsync([resent], WriteOrigin.Live, CancellationToken.None);

        result.Should().Equal(resent);
        _mockSignalRBroadcastService.Verify(
            x => x.BroadcastStorageCreateAsync(It.IsAny<string>(), It.IsAny<object>()), Times.Never);
        events.VerifyNoOtherCalls();
    }

    private ActivityService ServiceWithEvents(IDataEventSink<Activity> events) => new(
        _mockStateSpanService.Object,
        _mockSleepService.Object,
        _mockDocumentProcessingService.Object,
        _mockSignalRBroadcastService.Object,
        events,
        _mockActivityDecomposer.Object,
        _mockHeartRateService.Object,
        _mockStepCountService.Object,
        _mockLogger.Object);

    /// <summary>
    /// What the decomposer reports for <paramref name="batch"/>: each activity created, unless it is
    /// <paramref name="unchanged"/>, <paramref name="updated"/> or <paramref name="deletedByUser"/>. A sleep activity is created as
    /// the activity of its stored session, as the decomposer reports it.
    /// </summary>
    private static ActivityDecomposition Decomposed(
        IReadOnlyList<Activity> batch, Activity? unchanged = null, Activity? deletedByUser = null, Activity? updated = null)
    {
        var decomposition = new ActivityDecomposition();
        var groups = batch.Select(_ => Guid.CreateVersion7()).ToList();
        decomposition.Begin(groups);
        for (var i = 0; i < batch.Count; i++)
        {
            if (ReferenceEquals(batch[i], deletedByUser))
            {
                decomposition.DeletedByUser(i);
                continue;
            }
            var record = Classifier.Classify(batch[i]) == ActivityDestination.SleepSession
                ? new Activity { Id = Guid.NewGuid().ToString(), Type = batch[i].Type, Mills = batch[i].Mills }
                : new object();
            decomposition.RecordOwners[record] = groups[i];
            (ReferenceEquals(batch[i], unchanged) ? decomposition.UnchangedRecords
                : ReferenceEquals(batch[i], updated) ? decomposition.UpdatedRecords
                : decomposition.CreatedRecords).Add(record);
        }
        return decomposition;
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("exercise")]
    [InlineData("sleep")]
    public async Task CountActivitiesAsync_WithAFindThatHasNoConditions_CountsEverySourceUnfiltered(string? find)
    {
        _mockStateSpanService
            .Setup(s => s.GetActivitiesAsync(
                It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, int _, DateTime? _, DateTime? to, CancellationToken _) => StartedBy(new List<Activity>
            {
                new() { Id = "1", Type = "exercise", Mills = 1000 },
                new() { Id = "2", Type = "meal", Mills = 2000 },
            }, to));
        _mockSleepService
            .Setup(s => s.CountSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(),
                It.IsAny<SleepSource?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(5);

        var count = await _activityService.CountActivitiesAsync(find, CancellationToken.None);

        count.Should().Be(7);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountActivitiesAsync_WithBracketedFieldFilter_CountsOnlyTheMatchingActivities()
    {
        _mockStateSpanService
            .Setup(s => s.GetActivitiesAsync(
                It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, int _, DateTime? _, DateTime? to, CancellationToken _) => StartedBy(new List<Activity>
            {
                new() { Id = "1", Type = "exercise", Mills = 1000 },
                new() { Id = "2", Type = "exercise", Mills = 2000 },
                new() { Id = "3", Type = "walking", Mills = 3000 },
            }, to));
        _mockHeartRateService
            .Setup(s => s.GetStoredHeartRatesAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, int _, DateTime? _, DateTime? to, CancellationToken _) => StartedBy([new HeartRate { Id = Guid.NewGuid().ToString(), Type = "heartrate", Mills = 4000 }], to));
        _mockStepCountService
            .Setup(s => s.GetStoredStepCountsAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<StepCount>());
        _mockSleepService
            .Setup(s => s.GetSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(), It.IsAny<SleepSource?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<SleepSession>());

        var count = await _activityService.CountActivitiesAsync("find[type]=exercise", CancellationToken.None);

        count.Should().Be(2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountActivitiesAsync_WithATimeBound_PassesItToEverySource()
    {
        var bounds = new Dictionary<string, (DateTime? From, DateTime? To)>();
        _mockStateSpanService
            .Setup(s => s.GetActivitiesAsync(
                It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<int, int, DateTime?, DateTime?, CancellationToken>((_, _, from, to, _) => bounds["stateSpans"] = (from, to))
            .ReturnsAsync(Enumerable.Empty<Activity>());
        _mockHeartRateService
            .Setup(s => s.GetStoredHeartRatesAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<int, int, DateTime?, DateTime?, CancellationToken>((_, _, from, to, _) => bounds["heartRates"] = (from, to))
            .ReturnsAsync(Enumerable.Empty<HeartRate>());
        _mockStepCountService
            .Setup(s => s.GetStoredStepCountsAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<int, int, DateTime?, DateTime?, CancellationToken>((_, _, from, to, _) => bounds["stepCounts"] = (from, to))
            .ReturnsAsync(Enumerable.Empty<StepCount>());
        _mockSleepService
            .Setup(s => s.GetSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(), It.IsAny<SleepSource?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<DateTime?, DateTime?, SleepSessionType?, SleepSource?, int, int, bool, bool, CancellationToken>(
                (from, to, _, _, _, _, _, _, _) => bounds["sleep"] = (from, to))
            .ReturnsAsync(Enumerable.Empty<SleepSession>());

        await _activityService.CountActivitiesAsync(
            "find[created_at][$gte]=2026-01-01T00:00:00Z&find[created_at][$lte]=2026-02-01T00:00:00Z", CancellationToken.None);

        var expectedFrom = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var expectedTo = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        bounds.Keys.Should().BeEquivalentTo("stateSpans", "heartRates", "stepCounts", "sleep");
        bounds.Values.Should().OnlyContain(b => b.From == expectedFrom && b.To == expectedTo);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountActivitiesAsync_WithAFieldFilter_CountsSleepSessionsThatMatchAndStartInsideTheBound()
    {
        var lower = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        _mockStateSpanService
            .Setup(s => s.GetActivitiesAsync(
                It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<Activity>());
        _mockHeartRateService
            .Setup(s => s.GetStoredHeartRatesAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<HeartRate>());
        _mockStepCountService
            .Setup(s => s.GetStoredStepCountsAsync(It.IsAny<int>(), 0, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<StepCount>());
        _mockSleepService
            .Setup(s => s.GetSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(), It.IsAny<SleepSource?>(),
                It.IsAny<int>(), 0, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? _, DateTime? to, SleepSessionType? _, SleepSource? _, int _, int _, bool _, bool _, CancellationToken _) => new[]
            {
                new SleepSession { Id = Guid.NewGuid().ToString(), StartTime = lower.AddHours(2), EndTime = lower.AddHours(9) },
                new SleepSession { Id = Guid.NewGuid().ToString(), StartTime = lower.AddHours(-3), EndTime = lower.AddHours(5) },
            }.Where(session => to is null || session.StartTime <= to));

        var count = await _activityService.CountActivitiesAsync(
            "find[created_at][$gte]=2026-01-01T00:00:00Z&find[type]=sleep", CancellationToken.None);

        count.Should().Be(1);
    }

    /// <summary>
    /// The over-fetch is <c>count + skip</c>, which overflows int for a large skip and hands every
    /// source a negative fetch count. Clamping keeps it inside the service's own over-fetch bound;
    /// paging past the end of the merged set then yields nothing, which is correct. The expected
    /// value mirrors the service's private <c>MaxOverFetch</c>, which is deliberately not shared
    /// with the controller-level ceilings.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetActivitiesAsync_SaturatesTheOverFetchInsteadOfOverflowing()
    {
        int observedFetchCount = 0;
        _mockHeartRateService
            .Setup(s => s.GetStoredHeartRatesAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback((int count, int _, DateTime? _, DateTime? _, CancellationToken _) => observedFetchCount = count)
            .ReturnsAsync(Enumerable.Empty<HeartRate>());
        _mockStateSpanService
            .Setup(s => s.GetActivitiesAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<Activity>());

        var result = await _activityService.GetActivitiesAsync(
            count: 1, skip: int.MaxValue, cancellationToken: CancellationToken.None);

        observedFetchCount.Should().Be(100_000);
        result.Should().BeEmpty();
    }

    public static TheoryData<string, string[], ActivityDestination> RoutingBodies => new()
    {
        { "hr-bpm", ["bpm"], ActivityDestination.HeartRate },
        { "exercise", ["metric"], ActivityDestination.StepCount },
        { "steps-total", ["steps"], ActivityDestination.StepCount },
        { "sleep", [], ActivityDestination.SleepSession },
        { "nap", [], ActivityDestination.SleepSession },
        { "exercise", [], ActivityDestination.StateSpan },
        { "sleep", ["bpm"], ActivityDestination.HeartRate },
        { "nap", ["metric"], ActivityDestination.StepCount },
    };

    private static Activity RoutingBody(string type, string[] keys) => new()
    {
        Id = "60a1b2c3d4e5f67890123456",
        Type = type,
        Mills = 1_780_000_000_000,
        Duration = 60,
        AdditionalProperties = keys.ToDictionary(k => k, object (_) => 60),
    };

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(RoutingBodies))]
    public async Task CreateActivitiesAsync_StoresEachBodyWhereClassifySays(
        string type, string[] keys, ActivityDestination expected)
    {
        var body = RoutingBody(type, keys);
        _mockActivityDecomposer
            .Setup(d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Activity> batch, WriteOrigin _, CancellationToken _) => Decomposed(batch));
        _mockStateSpanService
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Activity> a, WriteOrigin _, CancellationToken _) => [.. a]);

        await _activityService.CreateActivitiesAsync([body], WriteOrigin.Live, CancellationToken.None);

        Classifier.Classify(body).Should().Be(expected);
        var decomposed = expected is ActivityDestination.HeartRate or ActivityDestination.StepCount or ActivityDestination.SleepSession;
        _mockActivityDecomposer.Verify(
            d => d.DecomposeBatchAsync(It.Is<IReadOnlyList<Activity>>(batch => batch.Contains(body)), WriteOrigin.Live, It.IsAny<CancellationToken>()),
            decomposed ? Times.Once() : Times.Never());
        _mockSleepService.Verify(
            s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockStateSpanService.Verify(
            s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            expected == ActivityDestination.StateSpan ? Times.Once() : Times.Never());
    }

    /// <summary>
    /// An update with an id that is not a sleep session's primary key upserts a sleep session for a
    /// body <see cref="IActivityDecomposer.Classify"/> calls one, and updates the state span the id
    /// names for every other body, sensor data included.
    /// </summary>
    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(RoutingBodies))]
    public async Task UpdateActivityAsync_UpsertsASleepSessionOnlyWhereClassifySays(
        string type, string[] keys, ActivityDestination expected)
    {
        var body = RoutingBody(type, keys);
        _mockSleepService
            .Setup(s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SleepSession s, CancellationToken _) => s);
        _mockStateSpanService
            .Setup(s => s.UpdateActivityAsync(It.IsAny<string>(), It.IsAny<Activity>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Activity a, WriteOrigin _, CancellationToken _) => a);

        await _activityService.UpdateActivityAsync(body.Id!, body, WriteOrigin.Live, CancellationToken.None);

        Classifier.Classify(body).Should().Be(expected);
        var sleep = expected == ActivityDestination.SleepSession;
        _mockSleepService.Verify(
            s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()),
            sleep ? Times.Once() : Times.Never());
        _mockStateSpanService.Verify(
            s => s.UpdateActivityAsync(body.Id!, It.IsAny<Activity>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            sleep ? Times.Never() : Times.Once());
        _mockActivityDecomposer.Verify(
            d => d.DecomposeBatchAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
