using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// The patterns an <see cref="AlarmVibrationSettings.Pattern"/> can name. The wire names are what a profile
/// stores; <see cref="AlarmVibrationPatterns"/> holds what each one vibrates.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlarmVibrationPattern>))]
public enum AlarmVibrationPattern
{
    [EnumMember(Value = "sound"), JsonStringEnumMemberName("sound")] Sound,
    [EnumMember(Value = "short"), JsonStringEnumMemberName("short")] Short,
    [EnumMember(Value = "long"), JsonStringEnumMemberName("long")] Long,
    [EnumMember(Value = "sos"), JsonStringEnumMemberName("sos")] Sos,
    [EnumMember(Value = "continuous"), JsonStringEnumMemberName("continuous")] Continuous,
}

/// <summary>
/// Pulls <see cref="AlarmVibrationPattern"/> into the generated client, which is where the web reads the
/// patterns a profile can choose from; the web never reads this response.
/// </summary>
public class AlarmVibrationPatternsMetadata
{
    public IReadOnlyList<AlarmVibrationPattern> Patterns { get; set; } = Enum.GetValues<AlarmVibrationPattern>();
}

/// <summary>
/// The vibration an in-app alarm plays, as milliseconds of vibration and pause by turns: the patterns an
/// <see cref="AlarmVibrationSettings.Pattern"/> names, and the pattern of each built-in sound.
/// </summary>
public static class AlarmVibrationPatterns
{
    /// <summary>The <see cref="AlarmVibrationSettings.Pattern"/> that vibrates the pattern of the profile's sound.</summary>
    public static readonly string Sound = EnumWireNames<AlarmVibrationPattern>.Of(AlarmVibrationPattern.Sound);

    /// <summary>What a sound with no pattern of its own vibrates, a custom sound among them.</summary>
    private static readonly int[] Default = [200, 100, 200];

    private static readonly Dictionary<AlarmVibrationPattern, int[]> Named = new()
    {
        [AlarmVibrationPattern.Short] = Default,
        [AlarmVibrationPattern.Long] = [600, 200, 600],
        [AlarmVibrationPattern.Sos] = [100, 100, 100, 100, 100, 300, 300, 100, 300, 100, 300, 300, 100, 100, 100, 100, 100],
        [AlarmVibrationPattern.Continuous] = [1000],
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

    /// <summary>The built-in sound ids, which the web's <c>BUILT_IN_SOUND_IDS</c> holds a copy of.</summary>
    public static IReadOnlyCollection<string> BuiltInSoundIds => BySound.Keys;

    /// <summary>
    /// The pattern the profile vibrates: its <see cref="AlarmVibrationSettings.CustomPattern"/> when that
    /// vibrates at all and holds no negative duration, else the pattern its
    /// <see cref="AlarmVibrationSettings.Pattern"/> names. <see cref="Sound"/>, and a name this table does not
    /// hold, give the pattern of <paramref name="soundId"/>, the sound the alarm plays.
    /// </summary>
    public static List<int> For(AlarmProfileConfiguration profile, string soundId)
    {
        var vibration = profile.Vibration;
        if (vibration?.CustomPattern is { } custom && custom.Any(ms => ms > 0) && custom.All(ms => ms >= 0))
        {
            return [.. custom];
        }

        if (EnumWireNames<AlarmVibrationPattern>.Parse(vibration?.Pattern) is { } name
            && Named.TryGetValue(name, out var named))
        {
            return [.. named];
        }

        return [.. BySound.GetValueOrDefault(soundId) ?? Default];
    }
}
