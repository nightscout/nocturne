using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.Core.Models.Tests.Configuration;

[Trait("Category", "Unit")]
public class AlarmProfileSelectionTests
{
    private static readonly TimeZoneInfo Brisbane = TimeZoneInfo.CreateCustomTimeZone("tenant", TimeSpan.FromHours(10), "tenant", "tenant");

    // 2026-12-09 is a Wednesday (day 3).
    private static DateTimeOffset UtcAt(int hour, int minute = 0, int day = 9) =>
        new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    private static AlarmProfileConfiguration Profile(
        string id,
        AlarmTriggerType type,
        int order = 0,
        bool enabled = true,
        AlarmScheduleSettings? schedule = null) =>
        new()
        {
            Id = id,
            AlarmType = type,
            DisplayOrder = order,
            Enabled = enabled,
            Schedule = schedule ?? new AlarmScheduleSettings(),
        };

    private static AlarmScheduleSettings Schedule(string start, string end, List<int>? days = null, string? zone = null) =>
        new()
        {
            Enabled = true,
            ActiveRanges = [new TimeRange { StartTime = start, EndTime = end }],
            ActiveDays = days,
            Timezone = zone,
        };

    private static string Pick(AlarmUrgency urgency, DateTimeOffset now, TimeZoneInfo? zone, params AlarmProfileConfiguration[] profiles) =>
        AlarmProfileSelection.Effective(profiles, urgency, now, zone).Id;

    [Fact]
    public void TheFirstEnabledProfileByDisplayOrderWins()
    {
        Pick(
            AlarmUrgency.Urgent,
            UtcAt(12),
            null,
            Profile("later", AlarmTriggerType.UrgentLow, order: 5),
            Profile("first", AlarmTriggerType.UrgentHigh, order: 1),
            Profile("middle", AlarmTriggerType.UrgentLow, order: 3)
        ).Should().Be("first");
    }

    [Fact]
    public void ADisabledProfileIsSkipped()
    {
        Pick(
            AlarmUrgency.Warning,
            UtcAt(12),
            null,
            Profile("off", AlarmTriggerType.Low, order: 0, enabled: false),
            Profile("on", AlarmTriggerType.High, order: 1)
        ).Should().Be("on");
    }

    [Theory]
    [InlineData(AlarmUrgency.Urgent, "urgent")]
    [InlineData(AlarmUrgency.Warning, "warning")]
    public void OnlyAProfileOfTheUrgencyCounts(AlarmUrgency urgency, string expected)
    {
        Pick(
            urgency,
            UtcAt(12),
            null,
            Profile("rising", AlarmTriggerType.RisingFast, order: 0),
            Profile("custom", AlarmTriggerType.Custom, order: 0),
            Profile("urgent", AlarmTriggerType.UrgentLow, order: 1),
            Profile("warning", AlarmTriggerType.High, order: 2)
        ).Should().Be(expected);
    }

    [Theory]
    [InlineData(AlarmUrgency.Urgent, AlarmTriggerType.UrgentLow)]
    [InlineData(AlarmUrgency.Warning, AlarmTriggerType.Low)]
    public void WithNoMatchTheGenericProfileOfTheUrgencyIsUsed(AlarmUrgency urgency, AlarmTriggerType expected)
    {
        var picked = AlarmProfileSelection.Effective(
            [Profile("wrong", urgency == AlarmUrgency.Urgent ? AlarmTriggerType.High : AlarmTriggerType.UrgentHigh)],
            urgency,
            UtcAt(12),
            null);

        picked.Should().BeEquivalentTo(AlarmProfileConfiguration.DefaultFor(expected));
    }

    [Fact]
    public void NoProfilesAtAllFallsBackToo()
    {
        AlarmProfileSelection.Effective(null, AlarmUrgency.Urgent, UtcAt(12), null)
            .AlarmType.Should().Be(AlarmTriggerType.UrgentLow);
    }

    [Fact]
    public void ADisabledScheduleIsAlwaysActive()
    {
        var schedule = Schedule("01:00", "02:00");
        schedule.Enabled = false;

        Pick(AlarmUrgency.Urgent, UtcAt(12), null, Profile("p", AlarmTriggerType.UrgentLow, schedule: schedule)).Should().Be("p");
    }

    [Theory]
    [InlineData(1, 59, "default-urgentlow")]
    [InlineData(2, 0, "p")]
    [InlineData(2, 30, "p")]
    [InlineData(3, 0, "p")]
    [InlineData(3, 1, "default-urgentlow")]
    public void AScheduleRangeIsReadInTheTenantZoneAndIncludesItsEnds(int utcHour, int minute, string expected)
    {
        // The tenant is at UTC+10, so 02:00 UTC is noon there and the range is 12:00 to 13:00.
        Pick(
            AlarmUrgency.Urgent,
            UtcAt(utcHour, minute),
            Brisbane,
            Profile("p", AlarmTriggerType.UrgentLow, schedule: Schedule("12:00", "13:00"))
        ).Should().Be(expected);
    }

    [Fact]
    public void AScheduleWithoutAZoneAndATenantWithoutOneReadsUtc()
    {
        Pick(AlarmUrgency.Urgent, UtcAt(12), null, Profile("p", AlarmTriggerType.UrgentLow, schedule: Schedule("12:00", "13:00")))
            .Should().Be("p");
    }

    [Fact]
    public void AScheduleOwnZoneBeatsTheTenantZone()
    {
        var schedule = Schedule("12:00", "13:00", zone: "UTC");

        Pick(AlarmUrgency.Urgent, UtcAt(12, 30), Brisbane, Profile("p", AlarmTriggerType.UrgentLow, schedule: schedule)).Should().Be("p");
        Pick(AlarmUrgency.Urgent, UtcAt(2, 30), Brisbane, Profile("p", AlarmTriggerType.UrgentLow, schedule: schedule)).Should().NotBe("p");
    }

    [Theory]
    [InlineData(22, 0, true)]
    [InlineData(23, 30, true)]
    [InlineData(0, 0, true)]
    [InlineData(6, 0, true)]
    [InlineData(6, 1, false)]
    [InlineData(12, 0, false)]
    [InlineData(21, 59, false)]
    public void ARangeThatCrossesMidnightIsActiveOnBothSides(int hour, int minute, bool active)
    {
        var picked = Pick(AlarmUrgency.Urgent, UtcAt(hour, minute), null, Profile("night", AlarmTriggerType.UrgentLow, schedule: Schedule("22:00", "06:00")));

        (picked == "night").Should().Be(active);
    }

    [Fact]
    public void ActiveDaysAreMatchedToTheLocalDay()
    {
        var schedule = Schedule("00:00", "23:59", days: [3]);

        Pick(AlarmUrgency.Urgent, UtcAt(12, day: 9), null, Profile("p", AlarmTriggerType.UrgentLow, schedule: schedule)).Should().Be("p");
        Pick(AlarmUrgency.Urgent, UtcAt(12, day: 10), null, Profile("p", AlarmTriggerType.UrgentLow, schedule: schedule)).Should().NotBe("p");
    }

    [Fact]
    public void ADayInTheTenantZoneIsNotTheUtcDay()
    {
        var schedule = Schedule("00:00", "23:59", days: [4]);

        // 20:00 UTC on Wednesday is 06:00 Thursday at UTC+10.
        Pick(AlarmUrgency.Urgent, UtcAt(20), Brisbane, Profile("p", AlarmTriggerType.UrgentLow, schedule: schedule)).Should().Be("p");
    }

    [Fact]
    public void TheAfterMidnightPartOfARangeBelongsToTheDayItStartedOn()
    {
        var schedule = Schedule("22:00", "06:00", days: [3]);
        var profile = Profile("p", AlarmTriggerType.UrgentLow, schedule: schedule);

        Pick(AlarmUrgency.Urgent, UtcAt(23, day: 9), null, profile).Should().Be("p");
        Pick(AlarmUrgency.Urgent, UtcAt(3, day: 10), null, profile).Should().Be("p");
        Pick(AlarmUrgency.Urgent, UtcAt(3, day: 9), null, profile).Should().NotBe("p");
        Pick(AlarmUrgency.Urgent, UtcAt(23, day: 10), null, profile).Should().NotBe("p");
    }

    [Fact]
    public void AnEnabledScheduleWithNoUsableRangeIsNeverActive()
    {
        var empty = new AlarmScheduleSettings { Enabled = true };
        var broken = Schedule("soon", "later");

        Pick(AlarmUrgency.Urgent, UtcAt(12), null,
            Profile("empty", AlarmTriggerType.UrgentLow, 0, schedule: empty),
            Profile("broken", AlarmTriggerType.UrgentLow, 1, schedule: broken))
            .Should().Be("default-urgentlow");
    }

    [Fact]
    public void AProfileOutOfScheduleLetsALaterOneWin()
    {
        Pick(
            AlarmUrgency.Urgent,
            UtcAt(12),
            null,
            Profile("night", AlarmTriggerType.UrgentLow, 0, schedule: Schedule("22:00", "06:00")),
            Profile("always", AlarmTriggerType.UrgentLow, 1)
        ).Should().Be("always");
    }

    [Theory]
    [InlineData(AlarmTriggerType.UrgentLow, (int)GlucoseConstants.VeryLowMgdl, "alarm-urgent", 5, AlarmPriority.Critical, true)]
    [InlineData(AlarmTriggerType.UrgentHigh, (int)GlucoseConstants.VeryHighMgdl, "alarm-urgent", 15, AlarmPriority.Critical, true)]
    [InlineData(AlarmTriggerType.Low, (int)GlucoseConstants.TargetBottomMgdl, "alarm-low", 15, AlarmPriority.High, false)]
    [InlineData(AlarmTriggerType.High, (int)GlucoseConstants.TargetTopMgdl, "alarm-high", 30, AlarmPriority.Normal, false)]
    public void TheGenericProfileCarriesTheTypeDefaults(
        AlarmTriggerType type, int threshold, string sound, int snooze, AlarmPriority priority, bool urgent)
    {
        var profile = AlarmProfileConfiguration.DefaultFor(type);

        profile.AlarmType.Should().Be(type);
        profile.Threshold.Should().Be(threshold);
        profile.Audio.SoundId.Should().Be(sound);
        profile.Snooze.DefaultMinutes.Should().Be(snooze);
        profile.Priority.Should().Be(priority);
        profile.Visual.ScreenFlash.Should().Be(urgent);
        profile.Visual.ShowEmergencyContacts.Should().Be(urgent);
        profile.OverrideQuietHours.Should().Be(urgent);
        profile.Enabled.Should().BeTrue();
    }

    [Fact]
    public void AForecastLowProfileCarriesItsLeadTime()
    {
        AlarmProfileConfiguration.DefaultFor(AlarmTriggerType.ForecastLow).ForecastLeadTimeMinutes.Should().Be(30);
        AlarmProfileConfiguration.DefaultFor(AlarmTriggerType.High).ForecastLeadTimeMinutes.Should().BeNull();
    }

    [Fact]
    public void ARangeOfASingleMinuteIsOnlyThatMinute()
    {
        var profile = Profile("p", AlarmTriggerType.UrgentLow, schedule: Schedule("12:00", "12:00"));

        Pick(AlarmUrgency.Urgent, UtcAt(12), null, profile).Should().Be("p");
        Pick(AlarmUrgency.Urgent, UtcAt(13), null, profile).Should().NotBe("p");
    }

    [Fact]
    public void AStoredNullRangeIsPassedOver()
    {
        var schedule = Schedule("12:00", "13:00");
        schedule.ActiveRanges.Insert(0, null!);

        Pick(AlarmUrgency.Urgent, UtcAt(12), null, Profile("p", AlarmTriggerType.UrgentLow, schedule: schedule)).Should().Be("p");
    }

    [Fact]
    public void AnEmptyActiveDaysListMeansEveryDay()
    {
        Pick(AlarmUrgency.Urgent, UtcAt(12), null, Profile("p", AlarmTriggerType.UrgentLow, schedule: Schedule("00:00", "23:59", days: [])))
            .Should().Be("p");
    }

    [Fact]
    public void TheLastMinuteOfAMidnightRangeStillBelongsToTheDayItStartedOn()
    {
        var profile = Profile("p", AlarmTriggerType.UrgentLow, schedule: Schedule("22:00", "06:00", days: [3]));

        Pick(AlarmUrgency.Urgent, UtcAt(6, day: 10), null, profile).Should().Be("p");
    }

    [Fact]
    public void ARangeWithAnUnreadableEndIsNotReadAsMidnight()
    {
        Pick(AlarmUrgency.Urgent, UtcAt(0), null, Profile("p", AlarmTriggerType.UrgentLow, schedule: Schedule("00:00", "later")))
            .Should().NotBe("p");
        Pick(AlarmUrgency.Urgent, UtcAt(0), null, Profile("p", AlarmTriggerType.UrgentLow, schedule: Schedule("soon", "00:00")))
            .Should().NotBe("p");
    }

    [Theory]
    [InlineData(12, 20, false)]
    [InlineData(12, 40, true)]
    [InlineData(12, 50, false)]
    public void MinutesCountInARange(int hour, int minute, bool active)
    {
        var picked = Pick(AlarmUrgency.Urgent, UtcAt(hour, minute), null, Profile("p", AlarmTriggerType.UrgentLow, schedule: Schedule("12:30", "12:45")));

        (picked == "p").Should().Be(active);
    }

    [Theory]
    [InlineData(AlarmTriggerType.High, "default-high", "High", "Above target range", (int)GlucoseConstants.TargetTopMgdl, "alarm-high", "var(--glucose-high)", 30, AlarmPriority.Normal)]
    [InlineData(AlarmTriggerType.Low, "default-low", "Low", "Below target range", (int)GlucoseConstants.TargetBottomMgdl, "alarm-low", "var(--glucose-low)", 15, AlarmPriority.High)]
    [InlineData(AlarmTriggerType.UrgentHigh, "default-urgenthigh", "Urgent High", "Critical high glucose alert", (int)GlucoseConstants.VeryHighMgdl, "alarm-urgent", "var(--glucose-very-high)", 15, AlarmPriority.Critical)]
    [InlineData(AlarmTriggerType.UrgentLow, "default-urgentlow", "Urgent Low", "Critical low glucose alert", (int)GlucoseConstants.VeryLowMgdl, "alarm-urgent", "var(--glucose-very-high)", 5, AlarmPriority.Critical)]
    [InlineData(AlarmTriggerType.RisingFast, "default-risingfast", "Rising Fast", "Glucose rising rapidly", 3, "alert", "var(--glucose-high)", 30, AlarmPriority.Normal)]
    [InlineData(AlarmTriggerType.FallingFast, "default-fallingfast", "Falling Fast", "Glucose falling rapidly", 3, "alert", "var(--primary)", 15, AlarmPriority.High)]
    [InlineData(AlarmTriggerType.StaleData, "default-staledata", "Stale Data", "No new readings received", 15, "alert", "var(--muted-foreground)", 30, AlarmPriority.Normal)]
    [InlineData(AlarmTriggerType.ForecastLow, "default-forecastlow", "Forecast Low", "Predicted to go low soon", 80, "alarm-low", "var(--glucose-low)", 15, AlarmPriority.High)]
    [InlineData(AlarmTriggerType.Custom, "default-custom", "Custom Alarm", "Custom glucose range alert", 100, "alarm-default", "var(--primary)", 30, AlarmPriority.Normal)]
    public void EveryTypeHasItsOwnGenericProfile(
        AlarmTriggerType type, string id, string name, string description, int threshold,
        string sound, string flashColor, int snooze, AlarmPriority priority)
    {
        var profile = AlarmProfileConfiguration.DefaultFor(type);

        profile.Id.Should().Be(id);
        profile.Name.Should().Be(name);
        profile.Description.Should().Be(description);
        profile.Threshold.Should().Be(threshold);
        profile.Audio.SoundId.Should().Be(sound);
        profile.Visual.FlashColor.Should().Be(flashColor);
        profile.Snooze.DefaultMinutes.Should().Be(snooze);
        profile.Priority.Should().Be(priority);
    }

    private static EffectiveAlarm Resolve(UserAlarmConfiguration config, bool quietHours = false) =>
        AlarmProfileSelection.Resolve(config, AlarmUrgency.Urgent, UtcAt(12), null, quietHours);

    private static UserAlarmConfiguration WithUrgentProfile(Action<AlarmProfileConfiguration> configure)
    {
        var profile = Profile("mine", AlarmTriggerType.UrgentLow);
        configure(profile);
        return new UserAlarmConfiguration { Profiles = [profile] };
    }

    [Fact]
    public void ResolvePlaysTheEffectiveProfile()
    {
        Resolve(WithUrgentProfile(_ => { })).Profile.Id.Should().Be("mine");
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public void ResolveFiresWhenAlarmsAreOnAndPlaysSoundWhenSoundAndTheProfileAudioAreOn(
        bool alarmsOn, bool soundOn, bool audioOn, bool plays)
    {
        var config = WithUrgentProfile(p => p.Audio.Enabled = audioOn);
        config.Enabled = alarmsOn;
        config.SoundEnabled = soundOn;

        var alarm = Resolve(config);

        alarm.Fire.Should().Be(alarmsOn);
        alarm.PlaySound.Should().Be(plays);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void QuietHoursMuteAProfileThatDoesNotOverrideThem(bool quietHours, bool overrides, bool plays)
    {
        var alarm = Resolve(WithUrgentProfile(p => p.OverrideQuietHours = overrides), quietHours);

        alarm.Fire.Should().BeTrue();
        alarm.PlaySound.Should().Be(plays);
    }

    [Fact]
    public void QuietHoursDoNotBringBackASoundThatIsSwitchedOff()
    {
        var config = WithUrgentProfile(p => p.OverrideQuietHours = true);
        config.SoundEnabled = false;

        Resolve(config, quietHours: true).PlaySound.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void ResolveServesTheUrgencyDefaultForABlankSoundId(string? soundId)
    {
        Resolve(WithUrgentProfile(p => p.Audio.SoundId = soundId)).SoundId
            .Should().Be(AlarmDefaultSounds.For(AlarmUrgency.Urgent));
    }

    [Fact]
    public void ResolvePlaysSoundForAStoredProfileWithoutAudioSettings()
    {
        Resolve(WithUrgentProfile(p => p.Audio = null!)).PlaySound.Should().BeTrue();
    }

    [Fact]
    public void ResolveSaysThereIsNoStoredProfileWhenTheUrgencyHasNone()
    {
        var config = new UserAlarmConfiguration { Profiles = [Profile("warn", AlarmTriggerType.High)] };

        var alarm = Resolve(config);

        alarm.HasStoredProfile.Should().BeFalse();
        alarm.Profile.Id.Should().Be("default-urgentlow");
    }

    [Fact]
    public void ResolveSaysThereIsAStoredProfileWhenItsScheduleIsNotActive()
    {
        var config = new UserAlarmConfiguration
        {
            Profiles = [Profile("night", AlarmTriggerType.UrgentLow, schedule: Schedule("22:00", "06:00"))],
        };

        var alarm = Resolve(config);

        alarm.HasStoredProfile.Should().BeTrue();
        alarm.Profile.Id.Should().Be("default-urgentlow");
    }

    [Fact]
    public void ResolveSaysThereIsAStoredProfileWhenItIsDisabled()
    {
        var config = new UserAlarmConfiguration
        {
            Profiles = [Profile("off", AlarmTriggerType.UrgentHigh, enabled: false)],
        };

        Resolve(config).HasStoredProfile.Should().BeTrue();
    }

    [Fact]
    public void ResolveSaysThereIsNoStoredProfileForAConfigurationWithoutAList()
    {
        Resolve(new UserAlarmConfiguration { Profiles = null! }).HasStoredProfile.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void ResolveVibratesWhenTheAlarmAndTheProfileBothVibrate(bool alarmOn, bool profileOn, bool vibrates)
    {
        var config = WithUrgentProfile(p => p.Vibration.Enabled = profileOn);
        config.VibrationEnabled = alarmOn;

        Resolve(config).Vibrate.Should().Be(vibrates);
    }

    [Fact]
    public void VibrationDoesNotNeedTheSound()
    {
        var config = WithUrgentProfile(_ => { });
        config.SoundEnabled = false;

        var alarm = Resolve(config);

        alarm.Vibrate.Should().BeTrue();
        alarm.PlaySound.Should().BeFalse();
    }

    [Fact]
    public void VibrationDoesNotNeedTheProfileAudio()
    {
        var alarm = Resolve(WithUrgentProfile(p => p.Audio.Enabled = false));

        alarm.Vibrate.Should().BeTrue();
        alarm.PlaySound.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void QuietHoursMuteTheVibrationAndTheSoundTogether(bool quietHours, bool overrides, bool expected)
    {
        var alarm = Resolve(WithUrgentProfile(p => p.OverrideQuietHours = overrides), quietHours);

        alarm.Vibrate.Should().Be(expected);
        alarm.PlaySound.Should().Be(expected);
    }

    [Fact]
    public void QuietHoursDoNotBringBackVibrationThatIsSwitchedOff()
    {
        var config = WithUrgentProfile(p => p.OverrideQuietHours = true);
        config.VibrationEnabled = false;

        Resolve(config, quietHours: true).Vibrate.Should().BeFalse();
    }

    [Fact]
    public void ResolveServesTheCustomPatternOverTheNamedOne()
    {
        var alarm = Resolve(WithUrgentProfile(p =>
        {
            p.Vibration.Pattern = "long";
            p.Vibration.CustomPattern = [50, 25, 0, 75];
        }));

        alarm.VibrationPattern.Should().Equal(50, 25, 0, 75);
    }

    [Theory]
    [InlineData("short", new[] { 200, 100, 200 })]
    [InlineData("long", new[] { 600, 200, 600 })]
    [InlineData("sos", new[] { 100, 100, 100, 100, 100, 300, 300, 100, 300, 100, 300, 300, 100, 100, 100, 100, 100 })]
    [InlineData("continuous", new[] { 1000 })]
    public void ResolveServesTheNamedPattern(string name, int[] pattern)
    {
        Resolve(WithUrgentProfile(p => p.Vibration.Pattern = name)).VibrationPattern.Should().Equal(pattern);
    }

    [Fact]
    public void EveryPatternButSoundVibratesAPatternOfItsOwn()
    {
        var soundPattern = Resolve(WithUrgentProfile(p => p.Audio.SoundId = "chime")).VibrationPattern;

        foreach (var pattern in Enum.GetValues<AlarmVibrationPattern>().Where(p => p != AlarmVibrationPattern.Sound))
        {
            var name = EnumWireNames<AlarmVibrationPattern>.Of(pattern);
            Resolve(WithUrgentProfile(p =>
            {
                p.Audio.SoundId = "chime";
                p.Vibration.Pattern = name;
            })).VibrationPattern.Should().NotEqual(soundPattern, "{0} must have an entry in the pattern table", name);
        }
    }

    [Fact]
    public void SoundNamesTheSoundMemberOnTheWire()
    {
        AlarmVibrationPatterns.Sound.Should().Be("sound");
    }

    [Theory]
    [InlineData("alarm-urgent", new[] { 200, 100, 200, 100, 400, 200, 200, 100, 200, 100, 400 })]
    [InlineData("alarm-high", new[] { 300, 150, 300, 150, 300 })]
    [InlineData("alarm-low", new[] { 400, 200, 400, 200, 600 })]
    [InlineData("alarm-default", new[] { 200, 100, 200, 100, 200 })]
    [InlineData("alert", new[] { 150, 75, 150, 75, 150 })]
    [InlineData("chime", new[] { 100, 50, 100 })]
    [InlineData("bell", new[] { 500, 200, 500 })]
    [InlineData("siren", new[] { 100, 50, 100, 50, 100, 50, 100, 50, 100 })]
    [InlineData("beep", new[] { 200 })]
    [InlineData("soft", new[] { 100, 100, 150 })]
    [InlineData("custom-3f2a", new[] { 200, 100, 200 })]
    public void ResolveServesThePatternOfTheSoundForSound(string soundId, int[] pattern)
    {
        var alarm = Resolve(WithUrgentProfile(p =>
        {
            p.Audio.SoundId = soundId;
            p.Vibration.Pattern = AlarmVibrationPatterns.Sound;
        }));

        alarm.VibrationPattern.Should().Equal(pattern);
    }

    [Theory]
    [InlineData(AlarmUrgency.Urgent, "alarm-urgent", new[] { 200, 100, 200, 100, 400, 200, 200, 100, 200, 100, 400 })]
    [InlineData(AlarmUrgency.Warning, "alarm-default", new[] { 200, 100, 200, 100, 200 })]
    public void AProfileWithNoSoundPlaysAndVibratesTheDefaultSoundOfTheUrgency(AlarmUrgency urgency, string sound, int[] pattern)
    {
        foreach (var audio in new AlarmAudioSettings?[] { null, new AlarmAudioSettings { SoundId = null! }, new AlarmAudioSettings { SoundId = "" } })
        {
            var profile = Profile("mine", urgency == AlarmUrgency.Urgent ? AlarmTriggerType.UrgentLow : AlarmTriggerType.Low);
            profile.Audio = audio!;
            var alarm = AlarmProfileSelection.Resolve(
                new UserAlarmConfiguration { Profiles = [profile] }, urgency, UtcAt(12), null, false);

            alarm.SoundId.Should().Be(sound);
            alarm.VibrationPattern.Should().Equal(pattern);
        }
    }

    [Fact]
    public void ANamedSoundIsServedAsItIs()
    {
        Resolve(WithUrgentProfile(p => p.Audio.SoundId = "chime")).SoundId.Should().Be("chime");
    }

    [Fact]
    public void ACustomPatternStillBeatsTheDefaultSoundOfTheUrgency()
    {
        var alarm = Resolve(WithUrgentProfile(p =>
        {
            p.Audio.SoundId = null!;
            p.Vibration.CustomPattern = [50, 25, 75];
        }));

        alarm.VibrationPattern.Should().Equal(50, 25, 75);
    }

    [Fact]
    public void ANamedPatternStillBeatsTheDefaultSoundOfTheUrgency()
    {
        var alarm = Resolve(WithUrgentProfile(p =>
        {
            p.Audio.SoundId = null!;
            p.Vibration.Pattern = "long";
        }));

        alarm.VibrationPattern.Should().Equal(600, 200, 600);
    }

    [Fact]
    public void EveryUrgencyDefaultSoundHasAVibrationPatternOfItsOwn()
    {
        foreach (var urgency in Enum.GetValues<AlarmUrgency>())
        {
            AlarmVibrationPatterns
                .For(new AlarmProfileConfiguration(), AlarmDefaultSounds.For(urgency))
                .Should().NotEqual(AlarmVibrationPatterns.For(new AlarmProfileConfiguration(), "custom-3f2a"), "{0}", urgency);
        }
    }

    [Fact]
    public void ANewProfileVibratesThePatternOfItsSound()
    {
        new AlarmVibrationSettings().Pattern.Should().Be(AlarmVibrationPatterns.Sound);
        Resolve(WithUrgentProfile(p => p.Audio.SoundId = "chime")).VibrationPattern.Should().Equal(100, 50, 100);
    }

    [Theory]
    [InlineData(new int[0])]
    [InlineData(new[] { 0, 0 })]
    [InlineData(new[] { 200, -100, 200 })]
    public void ResolveTreatsACustomPatternThatCannotVibrateAsUnset(int[] custom)
    {
        var alarm = Resolve(WithUrgentProfile(p =>
        {
            p.Vibration.Pattern = "long";
            p.Vibration.CustomPattern = [.. custom];
        }));

        alarm.VibrationPattern.Should().Equal(600, 200, 600);
    }

    [Fact]
    public void ResolveServesThePatternOfTheSoundForANameItDoesNotKnow()
    {
        var alarm = Resolve(WithUrgentProfile(p =>
        {
            p.Audio.SoundId = "bell";
            p.Vibration.Pattern = "pulse";
        }));

        alarm.VibrationPattern.Should().Equal(500, 200, 500);
    }

    [Fact]
    public void ResolveServesThePatternOfTheSoundForAProfileWithoutVibrationOrAudioSettings()
    {
        Resolve(WithUrgentProfile(p =>
        {
            p.Vibration = null!;
            p.Audio.SoundId = "alarm-default";
        })).VibrationPattern.Should().Equal(200, 100, 200, 100, 200);
        Resolve(WithUrgentProfile(p =>
        {
            p.Vibration = null!;
            p.Audio = null!;
        })).VibrationPattern.Should().Equal(200, 100, 200, 100, 400, 200, 200, 100, 200, 100, 400);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void ResolveServesTheUrgencyDefaultPatternForAProfileWithNoSoundId(string? soundId)
    {
        Resolve(WithUrgentProfile(p =>
        {
            p.Audio.SoundId = soundId;
            p.Vibration.Pattern = AlarmVibrationPatterns.Sound;
        })).VibrationPattern.Should().Equal(200, 100, 200, 100, 400, 200, 200, 100, 200, 100, 400);
    }

    [Fact]
    public void ResolveVibratesForAStoredProfileWithoutVibrationSettings()
    {
        Resolve(WithUrgentProfile(p => p.Vibration = null!)).Vibrate.Should().BeTrue();
    }

    [Theory]
    [InlineData(100, 80, 20, 80, 20)]
    [InlineData(50, 80, 20, 40, 10)]
    [InlineData(0, 80, 20, 0, 0)]
    [InlineData(33, 75, 15, 25, 5)]
    [InlineData(25, 90, 50, 23, 13)]
    [InlineData(100, 100, 0, 100, 0)]
    [InlineData(250, 80, 20, 80, 20)]
    [InlineData(-10, 80, 20, 0, 0)]
    public void ResolveScalesTheProfileVolumesByTheGlobalVolume(
        int global, int max, int start, int servedMax, int servedStart)
    {
        var config = WithUrgentProfile(p =>
        {
            p.Audio.MaxVolume = max;
            p.Audio.StartVolume = start;
        });
        config.GlobalVolume = global;

        var alarm = Resolve(config);

        alarm.MaxVolume.Should().Be(servedMax);
        alarm.StartVolume.Should().Be(servedStart);
    }

    [Fact]
    public void ResolveServesTheDefaultVolumesOfAStoredProfileWithoutAudioSettings()
    {
        var config = WithUrgentProfile(p => p.Audio = null!);
        config.GlobalVolume = 50;

        var alarm = Resolve(config);

        alarm.MaxVolume.Should().Be(50);
        alarm.StartVolume.Should().Be(10);
    }

    [Fact]
    public void ResolveOffersTheEnabledContactsWhenTheProfileShowsThem()
    {
        var config = WithUrgentProfile(p => p.Visual.ShowEmergencyContacts = true);
        config.EmergencyContacts =
        [
            new EmergencyContactConfig { Name = "Sam" },
            new EmergencyContactConfig { Name = "Off", Enabled = false },
        ];

        Resolve(config).EmergencyContacts.Select(c => c.Name).Should().Equal("Sam");
    }

    [Fact]
    public void ResolvePassesOverAStoredNullContact()
    {
        var config = WithUrgentProfile(p => p.Visual.ShowEmergencyContacts = true);
        config.EmergencyContacts = [null!, new EmergencyContactConfig { Name = "Sam" }];

        Resolve(config).EmergencyContacts.Select(c => c.Name).Should().Equal("Sam");
    }

    [Fact]
    public void ResolveOffersNoContactsWhenTheProfileDoesNotShowThem()
    {
        var config = WithUrgentProfile(p => p.Visual.ShowEmergencyContacts = false);
        config.EmergencyContacts = [new EmergencyContactConfig { Name = "Sam" }];

        Resolve(config).EmergencyContacts.Should().BeEmpty();
    }

    [Fact]
    public void ResolveOffersNoContactsForAStoredConfigurationWithoutAList()
    {
        var config = WithUrgentProfile(p => p.Visual.ShowEmergencyContacts = true);
        config.EmergencyContacts = null!;

        Resolve(config).EmergencyContacts.Should().BeEmpty();
    }
}
