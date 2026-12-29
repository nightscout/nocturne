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
    public async Task GetEffectiveAlarm_answersTheStoredProfileOfTheUrgency()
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

        var profile = OkValue<EffectiveAlarm>(
            (await controller.GetEffectiveAlarm(AlarmUrgency.Urgent)).Result).Profile;

        profile.Id.Should().Be("night-low");
        profile.Audio.SoundId.Should().Be("my-sound");
        profile.Snooze.DefaultMinutes.Should().Be(7);
    }

    [Fact]
    public async Task GetEffectiveAlarm_servesThePatternTheStoredProfileVibrates()
    {
        var database = NewDatabase();
        var controller = NewController(database);
        await controller.AddOrUpdateAlarmProfile(new AlarmProfileConfiguration
        {
            Id = "night-low",
            AlarmType = AlarmTriggerType.UrgentLow,
            Vibration = new AlarmVibrationSettings { Pattern = "long" },
        });

        var alarm = OkValue<EffectiveAlarm>((await controller.GetEffectiveAlarm(AlarmUrgency.Urgent)).Result);

        alarm.VibrationPattern.Should().Equal(600, 200, 600);
        JsonSerializer.Serialize(alarm).Should().Contain("\"vibrationPattern\":[600,200,600]");
    }

    [Fact]
    public async Task GetEffectiveAlarm_servesTheSoundOfTheGenericProfile_whenNoProfileIsStored()
    {
        var controller = NewController(NewDatabase());

        var alarm = OkValue<EffectiveAlarm>((await controller.GetEffectiveAlarm(AlarmUrgency.Warning)).Result);

        alarm.SoundId.Should().Be("alarm-low");
        JsonSerializer.Serialize(alarm).Should().Contain("\"soundId\":\"alarm-low\"");
    }

    [Fact]
    public async Task GetEffectiveAlarm_servesThePatternOfTheSound_forAStoredProfileThatNamesNone()
    {
        var database = NewDatabase();
        var controller = NewController(database);
        await controller.AddOrUpdateAlarmProfile(new AlarmProfileConfiguration
        {
            Id = "night-low",
            AlarmType = AlarmTriggerType.UrgentLow,
            Audio = new AlarmAudioSettings { SoundId = "siren" },
        });

        var alarm = OkValue<EffectiveAlarm>((await controller.GetEffectiveAlarm(AlarmUrgency.Urgent)).Result);

        alarm.VibrationPattern.Should().Equal(100, 50, 100, 50, 100, 50, 100, 50, 100);
    }

    [Fact]
    public async Task GetEffectiveAlarm_answersTheGenericProfile_whenTheTenantHasNoneOfTheUrgency()
    {
        var controller = NewController();

        var profile = OkValue<EffectiveAlarm>(
            (await controller.GetEffectiveAlarm(AlarmUrgency.Warning)).Result).Profile;

        profile.AlarmType.Should().Be(AlarmTriggerType.Low);
    }

    [Fact]
    public async Task GetEffectiveAlarm_readsTheScheduleInTheTenantZone()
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

        OkValue<EffectiveAlarm>((await inZone.GetEffectiveAlarm(AlarmUrgency.Warning)).Result)
            .Profile.Id.Should().Be("noon");
        OkValue<EffectiveAlarm>((await outOfZone.GetEffectiveAlarm(AlarmUrgency.Warning)).Result)
            .Profile.Id.Should().NotBe("noon");
    }

    [Fact]
    public async Task GetEffectiveAlarm_inDemoMode_picksFromTheSampleProfiles()
    {
        var controller = NewController(demoMode: true);

        var alarm = OkValue<EffectiveAlarm>(
            (await controller.GetEffectiveAlarm(AlarmUrgency.Urgent)).Result);

        alarm.Profile.Should().BeEquivalentTo(
            DemoAlarmConfiguration.Create().Profiles.Single(p => p.AlarmType == AlarmTriggerType.UrgentLow));
        alarm.Fire.Should().BeTrue();
        alarm.PlaySound.Should().BeTrue();
        alarm.EmergencyContacts.Select(c => c.Name).Should().Equal("Jane Doe");
    }

    [Fact]
    public async Task GetEffectiveAlarm_inDemoMode_playsAWarningThatDoesNotOverrideQuietHours()
    {
        var alarm = OkValue<EffectiveAlarm>(
            (await NewController(demoMode: true).GetEffectiveAlarm(AlarmUrgency.Warning)).Result);

        alarm.Profile.Id.Should().Be("demo-low");
        alarm.Profile.OverrideQuietHours.Should().BeFalse();
        alarm.PlaySound.Should().BeTrue();
    }

    [Fact]
    public async Task GetEffectiveAlarm_firesAndPlaysTheSound_whenAlarmsAndSoundAreOn()
    {
        var alarm = await EffectiveUrgentAlarm(new UserAlarmConfiguration());

        alarm.Fire.Should().BeTrue();
        alarm.PlaySound.Should().BeTrue();
    }

    [Fact]
    public async Task GetEffectiveAlarm_doesNotFire_whenAlarmsAreSwitchedOff()
    {
        var alarm = await EffectiveUrgentAlarm(new UserAlarmConfiguration { Enabled = false });

        alarm.Fire.Should().BeFalse();
    }

    [Fact]
    public async Task GetEffectiveAlarm_firesWithoutSound_whenSoundIsSwitchedOff()
    {
        var alarm = await EffectiveUrgentAlarm(new UserAlarmConfiguration { SoundEnabled = false });

        alarm.Fire.Should().BeTrue();
        alarm.PlaySound.Should().BeFalse();
    }

    [Fact]
    public async Task GetEffectiveAlarm_firesWithoutSound_whenTheProfileAudioIsOff()
    {
        var alarm = await EffectiveUrgentAlarm(new UserAlarmConfiguration
        {
            Profiles = [Urgent(p => p.Audio.Enabled = false)],
        });

        alarm.Fire.Should().BeTrue();
        alarm.PlaySound.Should().BeFalse();
    }

    [Fact]
    public async Task GetEffectiveAlarm_offersTheEnabledEmergencyContacts_whenTheProfileShowsThem()
    {
        var alarm = await EffectiveUrgentAlarm(new UserAlarmConfiguration
        {
            Profiles = [Urgent(p => p.Visual.ShowEmergencyContacts = true)],
            EmergencyContacts =
            [
                new EmergencyContactConfig { Name = "Sam", Phone = "0400 000 000" },
                new EmergencyContactConfig { Name = "Off", Enabled = false },
            ],
        });

        alarm.EmergencyContacts.Select(c => c.Name).Should().Equal("Sam");
    }

    [Fact]
    public async Task GetEffectiveAlarm_offersNoEmergencyContacts_whenTheProfileDoesNotShowThem()
    {
        var alarm = await EffectiveUrgentAlarm(new UserAlarmConfiguration
        {
            Profiles = [Urgent(p => p.Visual.ShowEmergencyContacts = false)],
            EmergencyContacts = [new EmergencyContactConfig { Name = "Sam", Phone = "0400 000 000" }],
        });

        alarm.EmergencyContacts.Should().BeEmpty();
    }

    /// <remarks>
    /// The tenant is in Brisbane, UTC+10 with no daylight saving: 13:00 UTC is 23:00 there, 18:00
    /// UTC is 04:00 the next morning, and 02:00 UTC is noon.
    /// </remarks>
    [Theory]
    [InlineData(true, 13, false, false, false)]
    [InlineData(true, 18, false, false, false)]
    [InlineData(true, 2, false, false, true)]
    [InlineData(false, 13, false, false, true)]
    [InlineData(false, 2, true, false, false)]
    [InlineData(true, 13, false, true, true)]
    [InlineData(true, 18, false, true, true)]
    [InlineData(false, 2, true, true, true)]
    public async Task GetEffectiveAlarm_mutesTheSoundInDoNotDisturb_unlessTheProfileOverridesQuietHours(
        bool scheduleOn, int utcHour, bool manualMute, bool overridesQuietHours, bool plays)
    {
        var service = new Mock<IUISettingsService>();
        service
            .Setup(s => s.GetAlarmConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserAlarmConfiguration
            {
                Profiles = [Urgent(p => p.OverrideQuietHours = overridesQuietHours)],
            });
        var schedule = new TenantAlertSettingsSnapshot(scheduleOn, new TimeOnly(22, 0), new TimeOnly(7, 0));
        var controller = NewControllerWithDoNotDisturb(
            service.Object,
            new DateTimeOffset(2026, 12, 9, utcHour, 0, 0, TimeSpan.Zero),
            "Australia/Brisbane",
            schedule,
            manualMute);

        var alarm = OkValue<EffectiveAlarm>((await controller.GetEffectiveAlarm(AlarmUrgency.Urgent)).Result);

        alarm.Fire.Should().BeTrue();
        alarm.PlaySound.Should().Be(plays);
    }

    [Theory]
    [InlineData(AlarmUrgency.Urgent, true, true)]
    [InlineData(AlarmUrgency.Urgent, false, false)]
    [InlineData(AlarmUrgency.Warning, true, false)]
    public async Task GetEffectiveAlarm_playsTheAlertOfACriticalRuleInDoNotDisturb_unlessTheSoundIsOff(
        AlarmUrgency urgency, bool soundEnabled, bool plays)
    {
        var service = new Mock<IUISettingsService>();
        service
            .Setup(s => s.GetAlarmConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserAlarmConfiguration
            {
                SoundEnabled = soundEnabled,
                Profiles = [Urgent(p => p.OverrideQuietHours = false)],
            });
        var controller = NewControllerWithDoNotDisturb(
            service.Object,
            new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero),
            "Australia/Brisbane",
            new TenantAlertSettingsSnapshot(false, new TimeOnly(22, 0), new TimeOnly(7, 0)),
            true);

        var alarm = OkValue<EffectiveAlarm>((await controller.GetEffectiveAlarm(urgency, ruleAlert: true)).Result);

        alarm.PlaySound.Should().Be(plays);
    }

    [Theory]
    [InlineData(typeof(StoreOutage))]
    [InlineData(typeof(JsonException))]
    public async Task GetEffectiveAlarm_reports500_whenTheStoredConfigurationCannotBeRead(Type failure)
    {
        var controller = NewController(UnreadableAlarmConfiguration((Exception)Activator.CreateInstance(failure)!).Object);

        var result = await controller.GetEffectiveAlarm(AlarmUrgency.Urgent);

        result.Result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public void GetEffectiveAlarm_isGatedOnTheAlertReadScope_andNotOpenToAViewerWithoutAnAccount()
    {
        var action = typeof(UISettingsController).GetMethod(nameof(UISettingsController.GetEffectiveAlarm))!;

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

    private static AlarmProfileConfiguration Urgent(Action<AlarmProfileConfiguration> configure)
    {
        var profile = new AlarmProfileConfiguration { Id = "mine", AlarmType = AlarmTriggerType.UrgentLow };
        configure(profile);
        return profile;
    }

    private static async Task<EffectiveAlarm> EffectiveUrgentAlarm(UserAlarmConfiguration config)
    {
        var service = new Mock<IUISettingsService>();
        service
            .Setup(s => s.GetAlarmConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);

        return OkValue<EffectiveAlarm>((await NewController(service.Object).GetEffectiveAlarm(AlarmUrgency.Urgent)).Result);
    }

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
