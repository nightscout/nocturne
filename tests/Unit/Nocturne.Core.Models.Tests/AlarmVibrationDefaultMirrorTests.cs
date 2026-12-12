using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Core.Models.Configuration;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// The web vibrates one pattern when no answer from the server gave it one, a failed profile read
/// among them, so it holds a copy of <c>AlarmVibrationPatterns.Default</c> in
/// <c>lib/audio/alarm-sounds.ts</c>. The server's default is read through <see cref="AlarmVibrationPatterns.For"/>,
/// as the pattern of a profile whose sound has none of its own. The web file is read as text with its
/// comments blanked; a declaration renamed, deleted or duplicated fails rather than passing on nothing.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class AlarmVibrationDefaultMirrorTests
{
    private static readonly string Source = Path.Combine(
        RepoTree.Root, "src", "Web", "packages", "app", "src", "lib", "audio", "alarm-sounds.ts");

    [Fact]
    public void The_web_fallback_pattern_is_the_servers_default()
    {
        var served = AlarmVibrationPatterns.For(new AlarmProfileConfiguration
        {
            Audio = new AlarmAudioSettings { SoundId = "custom-a-sound-with-no-pattern" },
            Vibration = new AlarmVibrationSettings { Pattern = AlarmVibrationPatterns.Sound },
        });

        Declared("SERVER_DEFAULT_VIBRATION_PATTERN").Should().Equal(served);
    }

    private static List<int> Declared(string name)
    {
        File.Exists(Source).Should().BeTrue($"{Source} holds the web's fallback vibration pattern");
        var text = File.ReadAllText(Source);
        text = Regex.Replace(text, @"/\*.*?\*/", match => Regex.Replace(match.Value, @"[^\r\n]", " "), RegexOptions.Singleline);
        text = Regex.Replace(text, @"//[^\r\n]*", match => new string(' ', match.Length));

        var matches = Regex.Matches(text, $@"(?m)^const {name}\b[^=\r\n]*=\s*\[(?<items>[\d,\s]*)\]\s*;");
        matches.Count.Should().Be(1, $"{Source} declares {name} once, as an array of whole number literals");
        return matches[0].Groups["items"].Value
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(int.Parse)
            .ToList();
    }
}
