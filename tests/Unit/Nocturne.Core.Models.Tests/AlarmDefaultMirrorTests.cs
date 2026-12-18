using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Core.Models.Configuration;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// The web plays and vibrates a default when no answer from the server gave one, a failed profile read among
/// them, so <c>lib/audio/alarm-sounds.ts</c> holds a copy of <c>AlarmVibrationPatterns.Default</c> and of
/// <see cref="AlarmDefaultSounds"/>, and <c>lib/audio/alarm-sound-ids.ts</c> holds the built-in sound ids of
/// <see cref="AlarmVibrationPatterns.BuiltInSoundIds"/>. The server's default pattern is read through
/// <see cref="AlarmVibrationPatterns.For"/>, as the pattern of a sound with none of its own. The web file is
/// read as text with its comments blanked; a declaration renamed, deleted or duplicated fails rather than
/// passing on nothing.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class AlarmDefaultMirrorTests
{
    private static readonly string Source = Path.Combine(
        RepoTree.Root, "src", "Web", "packages", "app", "src", "lib", "audio", "alarm-sounds.ts");

    private static readonly string SoundIdsSource = Path.Combine(
        RepoTree.Root, "src", "Web", "packages", "app", "src", "lib", "audio", "alarm-sound-ids.ts");

    [Fact]
    public void The_web_fallback_pattern_is_the_servers_default()
    {
        var served = AlarmVibrationPatterns.For(
            new AlarmProfileConfiguration { Vibration = new AlarmVibrationSettings { Pattern = AlarmVibrationPatterns.Sound } },
            "custom-a-sound-with-no-pattern");

        var matches = Declarations("SERVER_DEFAULT_VIBRATION_PATTERN", @"\[(?<items>[\d,\s]*)\]");
        matches[0].Groups["items"].Value
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(int.Parse)
            .Should().Equal(served);
    }

    [Fact]
    public void The_web_fallback_sound_of_each_urgency_is_the_servers_default()
    {
        var matches = Declarations("DEFAULT_SOUND_BY_URGENCY", @"\{(?<items>[^{}]*)\}");
        var declared = Regex.Matches(matches[0].Groups["items"].Value, @"\[AlarmUrgency\.(?<urgency>\w+)\]\s*:\s*""(?<sound>[^""]*)""")
            .ToDictionary(m => m.Groups["urgency"].Value, m => m.Groups["sound"].Value);

        declared.Should().BeEquivalentTo(
            Enum.GetValues<AlarmUrgency>().ToDictionary(u => u.ToString(), AlarmDefaultSounds.For));
    }

    [Fact]
    public void The_web_built_in_sound_ids_are_the_servers()
    {
        var matches = Declarations("BUILT_IN_SOUND_IDS", @"\[(?<items>[^\[\]]*)\](?:\s*as const)?", SoundIdsSource);
        Regex.Matches(matches[0].Groups["items"].Value, @"""(?<id>[^""]*)""")
            .Select(m => m.Groups["id"].Value)
            .Should().BeEquivalentTo(AlarmVibrationPatterns.BuiltInSoundIds);
    }

    private static MatchCollection Declarations(string name, string value, string? source = null)
    {
        source ??= Source;
        File.Exists(source).Should().BeTrue($"{source} holds the web's copy");
        var text = File.ReadAllText(source);
        text = Regex.Replace(text, @"/\*.*?\*/", match => Regex.Replace(match.Value, @"[^\r\n]", " "), RegexOptions.Singleline);
        text = Regex.Replace(text, @"//[^\r\n]*", match => new string(' ', match.Length));

        var matches = Regex.Matches(text, $@"(?m)^(?:export )?const {name}\b[^=\r\n]*=\s*{value}\s*;");
        matches.Count.Should().Be(1, $"{source} declares {name} once, as a literal");
        return matches;
    }
}
