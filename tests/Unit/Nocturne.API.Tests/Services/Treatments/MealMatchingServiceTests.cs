using System.Data.Common;
using System.Text.Json;
using Nocturne.Tests.Shared.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// Covers how a batch of food entries survives notification failures, and that one entry never
/// raises more than one live suggestion.
/// </summary>
[Trait("Category", "Unit")]
public class MealMatchingServiceTests
{
    private const string UserId = "user-1";

    private readonly Mock<IConnectorFoodEntryRepository> _foodEntryRepository = new();
    private readonly Mock<ICarbIntakeRepository> _carbIntakeRepository = new();
    private readonly Mock<IInAppNotificationService> _notificationService = new();
    private readonly Mock<IInAppNotificationRepository> _notificationRepository = new();
    private readonly Mock<IMyFitnessPalMatchingSettingsService> _settingsService = new();

    private static readonly DateTimeOffset ConsumedAt = new(2026, 7, 20, 8, 0, 0, TimeSpan.Zero);

    public MealMatchingServiceTests()
    {
        _settingsService
            .Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MyFitnessPalMatchingSettings());

        // Every entry has a carb intake it matches, so each one wants to raise a notification.
        _carbIntakeRepository
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CarbIntake
            {
                Id = Guid.CreateVersion7(),
                Carbs = 30,
                Timestamp = ConsumedAt.UtcDateTime,
            }]);
    }

    private MealMatchingService NewService(TimeProvider? time = null, string? tenantZoneId = null) =>
        new(_foodEntryRepository.Object,
            _carbIntakeRepository.Object,
            _notificationService.Object,
            _notificationRepository.Object,
            _settingsService.Object,
            NewTenantClock(tenantZoneId),
            time ?? TimeProvider.System,
            Mock.Of<ILogger<MealMatchingService>>());

    private static TenantClockResolver NewTenantClock(string? zoneId)
    {
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy
            .Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(zoneId);
        return new TenantClockResolver(
            therapy.Object,
            Mock.Of<ICategoryReadContext>(),
            new ShareClockDouble(therapy.Object),
            Mock.Of<ILogger<TenantClockResolver>>());
    }

    /// <summary>
    /// The same service over the real settings service whose repository fails on read.
    /// </summary>
    private MealMatchingService NewServiceOverABrokenSettingsStore()
    {
        var repository = new Mock<IMyFitnessPalMatchingSettingsRepository>();
        repository
            .Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(Mock.Of<DbException>());
        var settings = new MyFitnessPalMatchingSettingsService(repository.Object);

        return new MealMatchingService(
            _foodEntryRepository.Object,
            _carbIntakeRepository.Object,
            _notificationService.Object,
            _notificationRepository.Object,
            settings,
            NewTenantClock(null),
            TimeProvider.System,
            Mock.Of<ILogger<MealMatchingService>>());
    }

    private static ConnectorFoodEntry Entry(Guid id) => new()
    {
        Id = id,
        ConnectorSource = "myfitnesspal-connector",
        MealName = "Breakfast",
        Carbs = 30,
        ConsumedAt = ConsumedAt,
        Status = ConnectorFoodEntryStatus.Pending,
    };

    /// <summary>
    /// Through the real settings service over a repository whose read fails: a store that cannot
    /// be read leaves matching with no tenant answer at all, and the defaults it would otherwise
    /// fall back to have notifications on and a 30-minute window.
    /// </summary>
    [Fact]
    public async Task ProcessNewFoodEntriesAsync_overAnUnreadableSettingsStore_raisesNothing()
    {
        var id = Guid.NewGuid();
        _foodEntryRepository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Entry(id)]);
        var service = NewServiceOverABrokenSettingsStore();

        await service.ProcessNewFoodEntriesAsync(UserId, [id]);

        _notificationService.Verify(
            n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// A failed settings read is not a tenant who left the defaults: notifications default to on
    /// and the match window to 30 minutes, so processing on them notifies a tenant who switched
    /// notifications off and offers matches their own window excludes.
    /// </summary>
    [Fact]
    public async Task ProcessNewFoodEntriesAsync_RaisesNothingWhenTheSettingsReadFails()
    {
        _settingsService
            .Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(Mock.Of<DbException>());
        var id = Guid.NewGuid();
        _foodEntryRepository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Entry(id)]);

        await NewService().ProcessNewFoodEntriesAsync(UserId, [id]);

        _notificationService.Verify(
            n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ProcessNewFoodEntriesAsync_FilesTheActionsWithLabelKeys()
    {
        var id = Guid.NewGuid();
        _foodEntryRepository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Entry(id)]);
        List<NotificationActionDto>? filed = null;
        _notificationService
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .Callback<string, InAppNotificationType, string, NotificationCategory?, NotificationUrgency?, string?, string?, string?, string?,
                List<NotificationActionDto>?, ResolutionConditions?, Dictionary<string, object>?, CancellationToken>(
                (_, _, _, _, _, _, _, _, _, actions, _, _, _) => filed = actions)
            .ReturnsAsync(new InAppNotificationDto());

        await NewService().ProcessNewFoodEntriesAsync(UserId, [id]);

        filed.Should().NotBeNull();
        filed!.Select(a => a.Label).Should().Equal(
            NotificationLabel.Accept.ToWireString(),
            NotificationLabel.Review.ToWireString(),
            NotificationLabel.Dismiss.ToWireString());
        filed.Select(a => a.Variant).Should().Equal("default", "outline", "outline");
    }

    [Fact]
    public async Task ProcessNewFoodEntriesAsync_doesNotSwallowADefectInTheSettingsRead()
    {
        _settingsService
            .Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("defect"));

        await NewService()
            .Invoking(s => s.ProcessNewFoodEntriesAsync(UserId, [Guid.NewGuid()]))
            .Should()
            .ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task ProcessNewFoodEntriesAsync_KeepsGoingWhenOneEntryCannotBeNotified()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        _foodEntryRepository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ids.Select(Entry).ToList());

        FailNotificationFor(ids[0], Mock.Of<DbException>());

        await NewService().ProcessNewFoodEntriesAsync(UserId, ids);

        foreach (var id in ids.Skip(1))
        {
            _notificationService.Verify(
                n => n.CreateNotificationAsync(
                    UserId, It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                    It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                    It.IsAny<string?>(), id.ToString(), It.IsAny<List<NotificationActionDto>?>(),
                    It.IsAny<ResolutionConditions?>(), It.IsAny<Dictionary<string, object>?>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    private void FailNotificationFor(Guid entryId, Exception failure) =>
        _notificationService
            .Setup(n => n.CreateNotificationAsync(
                UserId, It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), entryId.ToString(), It.IsAny<List<NotificationActionDto>?>(),
                It.IsAny<ResolutionConditions?>(), It.IsAny<Dictionary<string, object>?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(NullReferenceException))]
    [InlineData(typeof(OperationCanceledException))]
    public async Task ProcessNewFoodEntriesAsync_ADefectOrACancellationOnOneEntry_ReachesTheCaller(Type failure)
    {
        var id = Guid.NewGuid();
        _foodEntryRepository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Entry(id)]);
        FailNotificationFor(id, (Exception)Activator.CreateInstance(failure)!);

        await NewService()
            .Invoking(s => s.ProcessNewFoodEntriesAsync(UserId, [id]))
            .Should()
            .ThrowAsync<Exception>()
            .Where(e => e.GetType() == failure);
    }

    [Fact]
    public async Task ProcessNewFoodEntriesAsync_DoesNotStackASecondSuggestionOnTheSameEntry()
    {
        var id = Guid.NewGuid();
        _foodEntryRepository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Entry(id)]);

        _notificationRepository
            .Setup(r => r.FindBySourceAsync(
                UserId, "meal_matching.suggested_match", id.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuggestionRaisedFor(id, ConsumedAt));

        await NewService().ProcessNewFoodEntriesAsync(UserId, [id]);

        _notificationService.Verify(
            n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        VerifyWithdrawn(id, Times.Never());
    }

    /// <summary>
    /// Accepting the old suggestion would attribute the food to the carb intake at the time the entry no longer has.
    /// </summary>
    [Fact]
    public async Task ProcessNewFoodEntriesAsync_WithdrawsTheSuggestionOfAnEntryThatMoved_AndNamesTheNewMatch()
    {
        var id = Guid.NewGuid();
        var atTheNewTime = new CarbIntake { Id = Guid.CreateVersion7(), Carbs = 30, Timestamp = ConsumedAt.UtcDateTime };
        ReturnsCarbIntakes(atTheNewTime);
        MovedSuggestion(id);
        var raised = new List<Dictionary<string, object>?>();
        _notificationService
            .Setup(n => n.CreateNotificationAsync(
                UserId, InAppNotificationType.MealMatchingSuggestedMatch, It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), id.ToString(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                Capture.In(raised), It.IsAny<CancellationToken>()));

        await NewService().ProcessNewFoodEntriesAsync(UserId, [id]);

        VerifyWithdrawn(id, Times.Once());
        raised.Should().ContainSingle().Which!["carbIntakeId"].Should().Be(atTheNewTime.Id);
    }

    [Fact]
    public async Task ProcessNewFoodEntriesAsync_WithdrawsTheSuggestionOfAnEntryThatMovedAwayFromEveryCarbIntake()
    {
        var id = Guid.NewGuid();
        ReturnsCarbIntakes();
        MovedSuggestion(id);

        await NewService().ProcessNewFoodEntriesAsync(UserId, [id]);

        VerifyWithdrawn(id, Times.Once());
    }

    private void ReturnsCarbIntakes(params CarbIntake[] carbIntakes) =>
        _carbIntakeRepository
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(carbIntakes);

    /// <summary>The entry is at <see cref="ConsumedAt"/>, and its active suggestion was raised ten hours before that.</summary>
    private void MovedSuggestion(Guid id)
    {
        _foodEntryRepository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Entry(id)]);
        _notificationRepository
            .Setup(r => r.FindBySourceAsync(
                UserId, "meal_matching.suggested_match", id.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuggestionRaisedFor(id, ConsumedAt.AddHours(-10)));
    }

    /// <summary>A suggestion as the store returns it, with its metadata read back from JSON.</summary>
    private static InAppNotification SuggestionRaisedFor(Guid id, DateTimeOffset consumedAt) => new()
    {
        SourceId = id.ToString(),
        Metadata = JsonSerializer.Deserialize<Dictionary<string, object>>(
            $$"""{"consumedAtMills":{{consumedAt.ToUnixTimeMilliseconds()}}}"""),
    };

    private void VerifyWithdrawn(Guid id, Times times) =>
        _notificationService.Verify(
            n => n.ArchiveBySourceAsync(
                UserId, InAppNotificationType.MealMatchingSuggestedMatch, id.ToString(),
                NotificationArchiveReason.ConditionMet, It.IsAny<CancellationToken>()),
            times);

    [Fact]
    public async Task ProcessNewFoodEntriesAsync_RaisesOneSuggestionForAnEntryWithNoneYet()
    {
        var id = Guid.NewGuid();
        _foodEntryRepository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Entry(id)]);

        await NewService().ProcessNewFoodEntriesAsync(UserId, [id]);

        _notificationService.Verify(
            n => n.CreateNotificationAsync(
                UserId, InAppNotificationType.MealMatchingSuggestedMatch, It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), id.ToString(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProcessNewFoodEntriesAsync_SuggestsTheNewestOfEquallyGoodMatches()
    {
        var id = Guid.NewGuid();
        _foodEntryRepository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Entry(id)]);
        CarbIntake At(int minutes) =>
            new() { Id = Guid.CreateVersion7(), Carbs = 30, Timestamp = ConsumedAt.UtcDateTime.AddMinutes(minutes) };
        var (newer, older) = (At(15), At(-15));
        ReturnsCarbIntakes(newer, older);

        await NewService().ProcessNewFoodEntriesAsync(UserId, [id]);

        _notificationService.Verify(
            n => n.CreateNotificationAsync(
                UserId, InAppNotificationType.MealMatchingSuggestedMatch, It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), id.ToString(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.Is<Dictionary<string, object>?>(m => newer.Id.Equals(m!["carbIntakeId"])), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// The title names the meal's hour and day on the tenant's clock, not the host's. At 00:10 on
    /// 21 July in Auckland it is still 20 July in UTC, so a host-zone or UTC comparison calls a
    /// meal eaten at 23:30 the evening before "today".
    /// </summary>
    [Theory]
    [InlineData("2026-07-21T00:10:00+12:00", "2026-07-20T23:30:00+12:00", "yesterday at 11:30pm")]
    [InlineData("2026-07-21T00:10:00+12:00", "2026-07-21T00:05:00+12:00", "at 12:05am")]
    [InlineData("2026-07-21T15:00:00+12:00", "2026-07-21T07:30:00+12:00", "at 7:30am")]
    public async Task ProcessNewFoodEntriesAsync_WordsTheMealTimeInTheTenantsDay(
        string now, string mealTime, string expectedPhrase)
    {
        var title = await RaisedTitleAsync(
            // The real clock answers in UTC, and the fake one keeps the offset it is given.
            new FakeTimeProvider(DateTimeOffset.Parse(now).ToUniversalTime()),
            "Pacific/Auckland",
            DateTimeOffset.Parse(mealTime));

        title.Should().Be($"Confirm you ate \"Breakfast\" {expectedPhrase}");
    }

    [Fact]
    public async Task ProcessNewFoodEntriesAsync_WordsTheMealTimeInUtcWhenTheTenantHasNoZone()
    {
        var title = await RaisedTitleAsync(
            new FakeTimeProvider(DateTimeOffset.Parse("2026-07-21T00:10:00+00:00")),
            tenantZoneId: null,
            DateTimeOffset.Parse("2026-07-20T23:30:00+00:00"));

        title.Should().Be("Confirm you ate \"Breakfast\" yesterday at 11:30pm");
    }

    private async Task<string> RaisedTitleAsync(TimeProvider time, string? tenantZoneId, DateTimeOffset mealTime)
    {
        _carbIntakeRepository
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CarbIntake
            {
                Id = Guid.CreateVersion7(),
                Carbs = 30,
                Timestamp = mealTime.UtcDateTime,
            }]);
        var id = Guid.NewGuid();
        var entry = Entry(id);
        entry.ConsumedAt = mealTime;
        _foodEntryRepository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([entry]);
        _foodEntryRepository
            .Setup(r => r.GetPendingInTimeRangeAsync(
                It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([entry]);

        string? title = null;
        _notificationService
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<NotificationUrgency?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, InAppNotificationType _, string t, NotificationCategory? _, NotificationUrgency? _,
                string? _, string? _, string? _, string? _, List<NotificationActionDto>? _,
                ResolutionConditions? _, Dictionary<string, object>? _, CancellationToken _) => title = t);

        await NewService(time, tenantZoneId).ProcessNewFoodEntriesAsync(UserId, [id]);

        return title.Should().NotBeNull().And.Subject!;
    }

    /// <summary>
    /// The suggestion carries the carb intake's own id, which is the key
    /// <see cref="MealMatchLinker.LinkAsync"/> writes to
    /// <c>treatment_foods.carb_intake_id</c>. Reading candidates through the legacy treatment
    /// projection produced either a bolus id or, once a never-populated <c>DbId</c> gated the
    /// result, no suggestions at all.
    /// </summary>
    [Fact]
    public async Task GetSuggestionsAsync_ReturnsTheMatchedCarbIntakeId()
    {
        var carbIntakeId = Guid.CreateVersion7();
        _carbIntakeRepository
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CarbIntake
            {
                Id = carbIntakeId,
                Carbs = 30,
                Timestamp = ConsumedAt.UtcDateTime,
            }]);

        _foodEntryRepository
            .Setup(r => r.GetPendingInTimeRangeAsync(
                It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Entry(Guid.NewGuid())]);

        var suggestions = await NewService().GetSuggestionsAsync(
            new MyFitnessPalMatchingSettings(), ConsumedAt.AddHours(-1), ConsumedAt.AddHours(1));

        suggestions.Should().ContainSingle()
            .Which.CarbIntakeId.Should().Be(carbIntakeId);
    }

    [Theory]
    [InlineData(0, 60, 100, 10, false)]
    [InlineData(0, 60, 100, 0, false)]
    [InlineData(0, 5, 100, 10, true)]
    [InlineData(0, 0, 0, 0, true)]
    [InlineData(50, 60, 20, 0, true)]
    [InlineData(50, 60, 19, 0, false)]
    [InlineData(50, 100, 100, 0, true)]
    [InlineData(50, 101, 100, 0, false)]
    public async Task GetSuggestionsAsync_MatchesOnTheGramsOrThePercentOfTheTreatmentsCarbs(
        double treatmentCarbs, decimal mealCarbs, int tolerancePercent, int toleranceGrams, bool matches)
    {
        _carbIntakeRepository
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CarbIntake
            {
                Id = Guid.CreateVersion7(),
                Carbs = treatmentCarbs,
                Timestamp = ConsumedAt.UtcDateTime,
            }]);
        var meal = Entry(Guid.NewGuid());
        meal.Carbs = mealCarbs;
        _foodEntryRepository
            .Setup(r => r.GetPendingInTimeRangeAsync(
                It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([meal]);

        var suggestions = await NewService().GetSuggestionsAsync(
            new MyFitnessPalMatchingSettings
            {
                MatchCarbTolerancePercent = tolerancePercent,
                MatchCarbToleranceGrams = toleranceGrams,
            },
            ConsumedAt.AddHours(-1),
            ConsumedAt.AddHours(1));

        suggestions.Count.Should().Be(matches ? 1 : 0);
    }

    [Theory]
    [InlineData(30, 30, 0, 1.0)]
    [InlineData(0, 0, 0, 1.0)]
    [InlineData(0, 5, 0, 0.6)]
    [InlineData(30, 36, 0, 0.92)]
    [InlineData(10, 25, 0, 0.6)]
    [InlineData(30, 30, 10, 0.8)]
    [InlineData(30, 30, 30, 0.4)]
    public async Task GetSuggestionsAsync_ScoresEqualCarbsPerfectAndOtherwiseByTheShareOfTheTreatmentsCarbsMissed(
        double treatmentCarbs, decimal mealCarbs, int minutesApart, double score)
    {
        _carbIntakeRepository
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CarbIntake
            {
                Id = Guid.CreateVersion7(),
                Carbs = treatmentCarbs,
                Timestamp = ConsumedAt.UtcDateTime.AddMinutes(minutesApart),
            }]);
        var meal = Entry(Guid.NewGuid());
        meal.Carbs = mealCarbs;
        _foodEntryRepository
            .Setup(r => r.GetPendingInTimeRangeAsync(
                It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([meal]);

        var suggestions = await NewService().GetSuggestionsAsync(
            new MyFitnessPalMatchingSettings { MatchCarbToleranceGrams = 20, MatchTimeWindowMinutes = 30 },
            ConsumedAt.AddHours(-1),
            ConsumedAt.AddHours(1));

        suggestions.Should().ContainSingle().Which.MatchScore.Should().BeApproximately(score, 1e-9);
    }

    /// <summary>
    /// A window holding more candidates than the fetch limit is truncated by the database, so
    /// the fetch has to be newest-first — the pending entries being matched are the recent
    /// ones, and oldest-first spends the whole budget on the far end of the range.
    /// </summary>
    [Fact]
    public async Task GetSuggestionsAsync_FetchesTheNewestCandidatesWhenTheWindowIsTruncated()
    {
        _foodEntryRepository
            .Setup(r => r.GetPendingInTimeRangeAsync(
                It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Entry(Guid.NewGuid())]);

        await NewService().GetSuggestionsAsync(new MyFitnessPalMatchingSettings(), ConsumedAt.AddMonths(-6), ConsumedAt);

        _carbIntakeRepository.Verify(
            s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), true,
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);
    }

    /// <summary>
    /// Npgsql rejects a DateTimeOffset carrying any offset but zero against a
    /// "timestamp with time zone", and binding a bare date off the query string gives one the
    /// server's own offset. Unnormalised, the whole Meals page 500s on any host that is not on
    /// UTC, which is every developer machine and no production one.
    /// </summary>
    [Fact]
    public async Task GetSuggestionsAsync_QueriesInUtcWhateverOffsetItIsHanded()
    {
        var captured = new List<DateTimeOffset>();
        _foodEntryRepository
            .Setup(r => r.GetPendingInTimeRangeAsync(
                It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback((DateTimeOffset from, DateTimeOffset to, CancellationToken _) =>
            {
                captured.Add(from);
                captured.Add(to);
            })
            .ReturnsAsync([]);

        var offset = TimeSpan.FromHours(10);
        var from = new DateTimeOffset(2026, 9, 8, 0, 0, 0, offset);

        await NewService().GetSuggestionsAsync(new MyFitnessPalMatchingSettings(), from, from.AddDays(1));

        captured.Should().OnlyContain(instant => instant.Offset == TimeSpan.Zero);
        captured[0].Should().Be(from);
    }

    [Theory]
    [InlineData(DismissMatchOutcome.Dismissed)]
    [InlineData(DismissMatchOutcome.AlreadyDismissed)]
    [InlineData(DismissMatchOutcome.AlreadyResolved)]
    [InlineData(DismissMatchOutcome.NotFound)]
    public async Task DismissMatchAsync_ReportsWhateverTheRepositoryDecidedAboutTheClaim(DismissMatchOutcome decided)
    {
        var foodEntryId = Guid.NewGuid();
        _foodEntryRepository
            .Setup(r => r.DismissAsync(foodEntryId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(decided);

        var outcome = await NewService().DismissMatchAsync(foodEntryId);

        outcome.Should().Be(decided);
    }
}
