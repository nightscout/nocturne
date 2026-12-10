using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Tests.Services.Profiles;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Entities;
using static Nocturne.API.Tests.Controllers.V4.Profiles.UISettingsControllerHarness;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

/// <summary>
/// Unit coverage for the per-profile alarm routes on <see cref="UISettingsController"/>. Each write
/// is asserted through the matching read: the profile list these routes edit is the same
/// <see cref="UserAlarmConfiguration"/> blob <c>GET notifications/alarms</c> returns.
/// </summary>
[Trait("Category", "Unit")]
public class UISettingsControllerAlarmProfileTests
{
    [Fact]
    public async Task AddOrUpdateAlarmProfile_isVisibleToGetAlarmConfiguration()
    {
        var controller = NewController();

        await controller.AddOrUpdateAlarmProfile(new AlarmProfileConfiguration
        {
            Id = "night-high",
            Name = "Nighttime High",
            AlarmType = AlarmTriggerType.High,
            Threshold = 220,
        });

        var profiles = await StoredProfiles(controller);
        profiles.Should().ContainSingle(p => p.Id == "night-high")
            .Which.Threshold.Should().Be(220);
    }

    [Fact]
    public async Task AddOrUpdateAlarmProfile_replacesAnExistingProfileInPlace()
    {
        var controller = NewController();

        await controller.AddOrUpdateAlarmProfile(new AlarmProfileConfiguration
        {
            Id = "night-high",
            Name = "Nighttime High",
            Threshold = 220,
        });
        await controller.AddOrUpdateAlarmProfile(new AlarmProfileConfiguration
        {
            Id = "night-high",
            Name = "Nighttime High",
            Threshold = 190,
        });

        var profiles = await StoredProfiles(controller);
        profiles.Should().ContainSingle().Which.Threshold.Should().Be(190);
    }

    [Fact]
    public async Task AddOrUpdateAlarmProfile_assignsAnId_soBlankIdProfilesDoNotCollide()
    {
        var controller = NewController();

        await controller.AddOrUpdateAlarmProfile(new AlarmProfileConfiguration
        {
            Id = string.Empty,
            Name = "First",
        });
        await controller.AddOrUpdateAlarmProfile(new AlarmProfileConfiguration
        {
            Id = string.Empty,
            Name = "Second",
        });

        var profiles = await StoredProfiles(controller);
        profiles.Should().HaveCount(2);
        profiles.Select(p => p.Id).Should().OnlyHaveUniqueItems().And.NotContain(string.Empty);
    }

    [Fact]
    public async Task DeleteAlarmProfile_removesItFromGetAlarmConfiguration()
    {
        var controller = NewController();

        await controller.AddOrUpdateAlarmProfile(new AlarmProfileConfiguration { Id = "keep" });
        await controller.AddOrUpdateAlarmProfile(new AlarmProfileConfiguration { Id = "drop" });

        await controller.DeleteAlarmProfile("drop");

        (await StoredProfiles(controller)).Select(p => p.Id).Should().Equal("keep");
    }

    [Fact]
    public async Task DeleteAlarmProfile_reports404_forAnUnknownProfile()
    {
        var controller = NewController();

        var result = await controller.DeleteAlarmProfile("never-existed");

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    /// <summary>
    /// An explicit JSON null binds over the property initialiser, so this column deserializes to no
    /// alarm configuration at all. Earlier versions could write it; the read has to cope rather than
    /// treat it as a failed read.
    /// </summary>
    [Fact]
    public async Task GetAlarmConfiguration_servesAnEmptyConfiguration_forALegacyNullAlarmColumn()
    {
        var database = NewDatabase();
        database.UISettings.Add(
            new UISettingsEntity
            {
                TenantId = database.TenantId,
                Notifications = """{"alarmConfiguration":null}""",
                AlarmConfiguration = "null",
            }
        );
        await database.SaveChangesAsync();

        var result = await NewController(database).GetAlarmConfiguration();

        OkValue<UserAlarmConfiguration>(result.Result).Profiles.Should().BeEmpty();
    }

    [Theory]
    [InlineData(typeof(StoreOutage))]
    [InlineData(typeof(JsonException))]
    public async Task GetAlarmConfiguration_reports500_whenTheStoredConfigurationCannotBeRead(Type failure)
    {
        var controller = NewController(UnreadableAlarmConfiguration((Exception)Activator.CreateInstance(failure)!).Object);

        var result = await controller.GetAlarmConfiguration();

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public async Task GetAlarmConfiguration_lets_aDefectEscape()
    {
        var controller = NewController(UnreadableAlarmConfiguration(new InvalidOperationException("defect")).Object);

        await controller.Invoking(c => c.GetAlarmConfiguration()).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task GetEffectiveAlarmProfile_answersTheStoredProfileOfTheUrgency()
    {
        var database = NewDatabase();
        var controller = NewController(database);
        await controller.AddOrUpdateAlarmProfile(new AlarmProfileConfiguration
        {
            Id = "night-low",
            AlarmType = AlarmTriggerType.UrgentLow,
            Audio = new AlarmAudioSettings { SoundId = "my-sound", MaxVolume = 60 },
            Snooze = new AlarmSnoozeSettings { DefaultMinutes = 7 },
        });

        var profile = OkValue<AlarmProfileConfiguration>(
            (await controller.GetEffectiveAlarmProfile(AlarmUrgency.Urgent)).Result);

        profile.Id.Should().Be("night-low");
        profile.Audio.SoundId.Should().Be("my-sound");
        profile.Snooze.DefaultMinutes.Should().Be(7);
    }

    [Fact]
    public async Task GetEffectiveAlarmProfile_answersTheGenericProfile_whenTheTenantHasNoneOfTheUrgency()
    {
        var controller = NewController();

        var profile = OkValue<AlarmProfileConfiguration>(
            (await controller.GetEffectiveAlarmProfile(AlarmUrgency.Warning)).Result);

        profile.AlarmType.Should().Be(AlarmTriggerType.Low);
    }

    [Fact]
    public async Task GetEffectiveAlarmProfile_readsTheScheduleInTheTenantZone()
    {
        var service = new Mock<IUISettingsService>();
        service
            .Setup(s => s.GetAlarmConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserAlarmConfiguration
            {
                Profiles =
                [
                    new AlarmProfileConfiguration
                    {
                        Id = "noon",
                        AlarmType = AlarmTriggerType.High,
                        Schedule = new AlarmScheduleSettings
                        {
                            Enabled = true,
                            ActiveRanges = [new TimeRange { StartTime = "12:00", EndTime = "13:00" }],
                        },
                    },
                ],
            });
        var now = new DateTimeOffset(2026, 12, 9, 2, 30, 0, TimeSpan.Zero);

        var inZone = NewControllerAt(service.Object, now, "Australia/Brisbane");
        var outOfZone = NewControllerAt(service.Object, now, "UTC");

        OkValue<AlarmProfileConfiguration>((await inZone.GetEffectiveAlarmProfile(AlarmUrgency.Warning)).Result)
            .Id.Should().Be("noon");
        OkValue<AlarmProfileConfiguration>((await outOfZone.GetEffectiveAlarmProfile(AlarmUrgency.Warning)).Result)
            .Id.Should().NotBe("noon");
    }

    [Fact]
    public async Task GetEffectiveAlarmProfile_inDemoMode_picksFromTheSampleProfiles()
    {
        var controller = NewController(demoMode: true);

        var profile = OkValue<AlarmProfileConfiguration>(
            (await controller.GetEffectiveAlarmProfile(AlarmUrgency.Urgent)).Result);

        profile.Id.Should().Be("default-urgent-low");
    }

    [Theory]
    [InlineData(typeof(StoreOutage))]
    [InlineData(typeof(JsonException))]
    public async Task GetEffectiveAlarmProfile_reports500_whenTheStoredConfigurationCannotBeRead(Type failure)
    {
        var controller = NewController(UnreadableAlarmConfiguration((Exception)Activator.CreateInstance(failure)!).Object);

        var result = await controller.GetEffectiveAlarmProfile(AlarmUrgency.Urgent);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public void GetEffectiveAlarmProfile_isGatedOnTheAlertReadScope_andNotOpenToAViewerWithoutAnAccount()
    {
        var action = typeof(UISettingsController).GetMethod(nameof(UISettingsController.GetEffectiveAlarmProfile))!;

        action.GetCustomAttribute<RequireScopeAttribute>()!.RequiredScopes.Should().Equal(Scope.AlertsRead);
        action.GetCustomAttribute<DenyNoAccountViewerAttribute>().Should().NotBeNull();
    }

    [Fact]
    public async Task AddOrUpdateAlarmProfile_lets_theFailureEscape_whenTheServiceFails()
    {
        var settingsService = new Mock<IUISettingsService>();
        settingsService
            .Setup(s => s.AddOrUpdateAlarmProfileAsync(
                It.IsAny<AlarmProfileConfiguration>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException());

        var act = () => NewController(settingsService.Object).AddOrUpdateAlarmProfile(
            new AlarmProfileConfiguration { Id = "night-high" });

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task DeleteAlarmProfile_lets_theFailureEscape_whenTheServiceFails()
    {
        var settingsService = new Mock<IUISettingsService>();
        settingsService
            .Setup(s => s.DeleteAlarmProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException());

        var act = () => NewController(settingsService.Object).DeleteAlarmProfile("night-high");

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    // ----- helpers -----

    private static async Task<List<AlarmProfileConfiguration>> StoredProfiles(
        UISettingsController controller
    )
    {
        var config = OkValue<UserAlarmConfiguration>(
            (await controller.GetAlarmConfiguration()).Result
        );

        return config.Profiles;
    }

    private static Mock<IUISettingsService> UnreadableAlarmConfiguration(Exception failure)
    {
        var settingsService = new Mock<IUISettingsService>();
        settingsService
            .Setup(s => s.GetAlarmConfigurationAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        return settingsService;
    }
}
