using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests.Entries;

[Trait("Category", "Unit")]
public class EntryLegacyStringKeyTests
{
    public static TheoryData<string, Func<Entry, string?>> TextKeys() => new()
    {
        { "units", e => e.Units },
        { "device", e => e.Device },
        { "notes", e => e.Notes },
        { "app", e => e.App },
        { "subject", e => e.Subject },
    };

    public static TheoryData<string, Func<Entry, string?>> Keys()
    {
        var keys = TextKeys();
        keys.Add("sysTime", e => e.SysTime);
        keys.Add("dateString", e => e.DateString);
        keys.Add("direction", e => e.Direction);
        return keys;
    }

    private static Entry Read(string key, string value) =>
        JsonSerializer.Deserialize<Entry>($$"""{"type":"sgv","sgv":100,"date":1768563315863,"{{key}}":{{value}}}""")!;

    [Theory]
    [MemberData(nameof(Keys))]
    public void AnObjectOrArrayValue_ReadsAsNull_AndLeavesTheRestOfTheEntry(string key, Func<Entry, string?> read)
    {
        foreach (var json in new[] { """{"code":2}""", """["warmup"]""" })
        {
            var entry = Read(key, json);

            entry.Sgv.Should().Be(100);
            read(entry).Should().BeNull(json);
        }
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public void ABoolValue_ReadsOnlyAsTheKeyDefines(string key, Func<Entry, string?> read)
    {
        var entry = Read(key, "true");

        entry.Sgv.Should().Be(100);
        read(entry).Should().Be(key == "direction" ? null : "true");
    }

    [Theory]
    [MemberData(nameof(TextKeys))]
    public void ANumberValue_ReadsAsItsText(string key, Func<Entry, string?> read)
    {
        read(Read(key, "5")).Should().Be("5");
        read(Read(key, "5.5")).Should().Be("5.5");
    }

    [Theory]
    [InlineData("units", "mg/dl")]
    [InlineData("device", "xDrip")]
    [InlineData("notes", "hello")]
    [InlineData("app", "loop")]
    [InlineData("subject", "me")]
    public void AStringValue_RoundTripsUnchanged(string key, string value)
    {
        var json = JsonSerializer.Serialize(Read(key, $"\"{value}\""));

        JsonDocument.Parse(json).RootElement.GetProperty(key).GetString().Should().Be(value);
    }
}
