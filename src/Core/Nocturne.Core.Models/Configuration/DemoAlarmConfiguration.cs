namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// The demo tenant's sample alarm configuration. Real tenants are deliberately not seeded with it:
/// profiles nobody configured would fire alarms nobody asked for.
/// </summary>
public static class DemoAlarmConfiguration
{
    public static UserAlarmConfiguration Create() =>
        new()
        {
            GlobalVolume = 70,
            Profiles =
            [
                Sample(AlarmTriggerType.UrgentLow, p =>
                {
                    p.Id = "demo-urgent-low";
                    p.Description = "Critical low glucose alarm";
                    p.DisplayOrder = 0;
                    p.PersistenceMinutes = 0;
                    p.Audio.AscendingVolume = true;
                    p.Audio.StartVolume = 50;
                }),
                Sample(AlarmTriggerType.Low, p =>
                {
                    p.Id = "demo-low";
                    p.Description = "Low glucose warning";
                    p.DisplayOrder = 1;
                    p.PersistenceMinutes = 5;
                    p.Audio.MaxVolume = 80;
                }),
                Sample(AlarmTriggerType.High, p =>
                {
                    p.Id = "demo-high";
                    p.Description = "High glucose warning";
                    p.DisplayOrder = 2;
                    p.PersistenceMinutes = 15;
                    p.Audio.MaxVolume = 70;
                }),
                Sample(AlarmTriggerType.UrgentHigh, p =>
                {
                    p.Id = "demo-urgent-high";
                    p.Description = "Critical high glucose alarm";
                    p.DisplayOrder = 3;
                    p.PersistenceMinutes = 10;
                    p.Priority = AlarmPriority.High;
                    p.Audio.AscendingVolume = true;
                    p.Audio.StartVolume = 40;
                    p.Audio.AscendDurationSeconds = 45;
                }),
            ],
            EmergencyContacts =
            [
                new EmergencyContactConfig
                {
                    Id = "demo-contact-1",
                    Name = "Jane Doe",
                    Phone = "+1 555-0123",
                },
            ],
        };

    private static AlarmProfileConfiguration Sample(
        AlarmTriggerType type,
        Action<AlarmProfileConfiguration> sample
    )
    {
        var profile = AlarmProfileConfiguration.DefaultFor(type);
        sample(profile);
        return profile;
    }
}
