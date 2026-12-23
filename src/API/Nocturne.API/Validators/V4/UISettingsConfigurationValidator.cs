using FluentValidation;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates the <see cref="UISettingsConfiguration"/> body: the features and notifications sections, as their
/// own endpoints validate them, and the devices and services sections. The connector catalog
/// (<see cref="ServicesSettings.AvailableServices"/>) is never stored from a body, so it has no rule.
/// </summary>
public class UISettingsConfigurationValidator : AbstractValidator<UISettingsConfiguration>
{
    public UISettingsConfigurationValidator()
    {
        RuleFor(x => x.Devices!).SetValidator(new DeviceSettingsValidator());
        RuleFor(x => x.Features).SetValidator(new FeatureSettingsValidator());
        RuleFor(x => x.Notifications!).SetValidator(new NotificationSettingsValidator());
        RuleFor(x => x.Services!).SetValidator(new ServicesSettingsValidator());
    }
}

/// <summary>Validates <see cref="DeviceSettings"/>: no null connected device.</summary>
public class DeviceSettingsValidator : AbstractValidator<DeviceSettings>
{
    public DeviceSettingsValidator()
    {
        RuleForEach(x => x.ConnectedDevices).NotNull();
    }
}

/// <summary>Validates <see cref="ServicesSettings"/>: no null connected service.</summary>
public class ServicesSettingsValidator : AbstractValidator<ServicesSettings>
{
    public ServicesSettingsValidator()
    {
        RuleForEach(x => x.ConnectedServices).NotNull();
    }
}

/// <summary>Validates <see cref="FeatureSettings"/>: no null widget.</summary>
public class FeatureSettingsValidator : AbstractValidator<FeatureSettings>
{
    public FeatureSettingsValidator()
    {
        RuleForEach(x => x.Widgets).NotNull();
    }
}

/// <summary>Validates <see cref="NotificationSettings"/> by its alarm configuration.</summary>
public class NotificationSettingsValidator : AbstractValidator<NotificationSettings>
{
    public NotificationSettingsValidator()
    {
        RuleFor(x => x.AlarmConfiguration).SetValidator(new UserAlarmConfigurationValidator());
    }
}

/// <summary>Validates <see cref="UserAlarmConfiguration"/>: no null profile, custom sound or emergency contact.</summary>
public class UserAlarmConfigurationValidator : AbstractValidator<UserAlarmConfiguration>
{
    public UserAlarmConfigurationValidator()
    {
        RuleForEach(x => x.Profiles).NotNull().SetValidator(new AlarmProfileConfigurationValidator());
        RuleForEach(x => x.CustomSounds).NotNull();
        RuleForEach(x => x.EmergencyContacts).NotNull();
    }
}

/// <summary>Validates <see cref="AlarmProfileConfiguration"/>: no null range in its schedule.</summary>
public class AlarmProfileConfigurationValidator : AbstractValidator<AlarmProfileConfiguration>
{
    public AlarmProfileConfigurationValidator()
    {
        RuleForEach(x => x.Schedule.ActiveRanges).NotNull().When(x => x.Schedule is not null);
    }
}
