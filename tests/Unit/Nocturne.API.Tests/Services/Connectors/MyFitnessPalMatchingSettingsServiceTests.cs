using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// The matching settings carry the notification switch and the window a food entry is matched
/// within, so the same invariant as <see cref="Nocturne.Core.Contracts.Profiles.IUISettingsService"/>
/// applies: a tenant that has saved nothing is not a read that failed.
/// </summary>
[Trait("Category", "Unit")]
public class MyFitnessPalMatchingSettingsServiceTests
{
    private static readonly Guid TenantId = Guid.Parse("66666666-6666-6666-6666-666666666666");

    [Fact]
    public async Task GetSettingsAsync_throwsTheStoreFailureRatherThanReturningDefaults()
    {
        var repository = new Mock<IMyFitnessPalMatchingSettingsRepository>();
        repository
            .Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(Mock.Of<DbException>());

        await new MyFitnessPalMatchingSettingsService(repository.Object)
            .Invoking(s => s.GetSettingsAsync())
            .Should()
            .ThrowAsync<DbException>();
    }

    [Fact]
    public async Task GetSettingsAsync_returnsDefaultsWhenTheTenantHasSavedNothing()
    {
        var stored = await NewService(NewContext()).GetSettingsAsync();

        stored.Should().BeEquivalentTo(new MyFitnessPalMatchingSettings());
    }

    [Fact]
    public async Task GetSettingsAsync_readsBackWhatWasSaved()
    {
        var context = NewContext();
        var service = NewService(context);

        await service.SaveSettingsAsync(
            new MyFitnessPalMatchingSettings
            {
                EnableMatchNotifications = false,
                MatchTimeWindowMinutes = 17,
            }
        );

        var stored = await service.GetSettingsAsync();

        stored.EnableMatchNotifications.Should().BeFalse();
        stored.MatchTimeWindowMinutes.Should().Be(17);
    }

    [Fact]
    public async Task SaveSettingsAsync_aSecondSaveReplacesEveryFieldOfTheOneRow()
    {
        var context = NewContext();
        var service = NewService(context);
        await service.SaveSettingsAsync(new MyFitnessPalMatchingSettings { MatchTimeWindowMinutes = 17 });

        var second = new MyFitnessPalMatchingSettings
        {
            MatchTimeWindowMinutes = 45,
            MatchCarbTolerancePercent = 7,
            MatchCarbToleranceGrams = 3,
            EnableMatchNotifications = false,
        };
        await service.SaveSettingsAsync(second);

        (await service.GetSettingsAsync()).Should().BeEquivalentTo(second);
        (await context.MyFitnessPalMatchingSettings.CountAsync()).Should().Be(1);
    }

    private static NocturneDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new NocturneDbContext(options) { TenantId = TenantId };
    }

    private static IMyFitnessPalMatchingSettingsService NewService(NocturneDbContext context)
    {
        return new MyFitnessPalMatchingSettingsService(
            new MyFitnessPalMatchingSettingsRepository(context.AsFactory())
        );
    }
}
