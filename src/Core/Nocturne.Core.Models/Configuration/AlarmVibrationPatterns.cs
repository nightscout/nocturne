namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// The vibration an in-app alarm plays, as milliseconds of vibration and pause by turns: the patterns an
/// <see cref="AlarmVibrationSettings.Pattern"/> names, and the pattern of each built-in sound.
/// </summary>
public static class AlarmVibrationPatterns
{
    /// <summary>The <see cref="AlarmVibrationSettings.Pattern"/> that vibrates the pattern of the profile's sound.</summary>
    public const string Sound = "sound";

    /// <summary>What a sound with no pattern of its own vibrates, a custom sound among them.</summary>
    private static readonly int[] Default = [200, 100, 200];

    private static readonly Dictionary<string, int[]> Named = new(StringComparer.Ordinal)
    {
        ["short"] = Default,
        ["long"] = [600, 200, 600],
        ["sos"] = [100, 100, 100, 100, 100, 300, 300, 100, 300, 100, 300, 300, 100, 100, 100, 100, 100],
        ["continuous"] = [1000],
    };

    private static readonly Dictionary<string, int[]> BySound = new(StringComparer.Ordinal)
    {
        ["alarm-urgent"] = [200, 100, 200, 100, 400, 200, 200, 100, 200, 100, 400],
        ["alarm-high"] = [300, 150, 300, 150, 300],
        ["alarm-low"] = [400, 200, 400, 200, 600],
        ["alarm-default"] = [200, 100, 200, 100, 200],
        ["alert"] = [150, 75, 150, 75, 150],
        ["chime"] = [100, 50, 100],
        ["bell"] = [500, 200, 500],
        ["siren"] = [100, 50, 100, 50, 100, 50, 100, 50, 100],
        ["beep"] = [200],
        ["soft"] = [100, 100, 150],
    };

    /// <summary>
    /// The pattern the profile vibrates: its <see cref="AlarmVibrationSettings.CustomPattern"/> when that
    /// vibrates at all and holds no negative duration, else the pattern its
    /// <see cref="AlarmVibrationSettings.Pattern"/> names. <see cref="Sound"/>, and a name this table does not
    /// hold, give the pattern of the profile's sound.
    /// </summary>
    public static List<int> For(AlarmProfileConfiguration profile)
    {
        var vibration = profile.Vibration;
        if (vibration?.CustomPattern is { } custom && custom.Any(ms => ms > 0) && custom.All(ms => ms >= 0))
        {
            return [.. custom];
        }

        if (vibration?.Pattern is { } name && Named.TryGetValue(name, out var named))
        {
            return [.. named];
        }

        var soundId = profile.Audio?.SoundId;
        return [.. (soundId is null ? null : BySound.GetValueOrDefault(soundId)) ?? Default];
    }
}
