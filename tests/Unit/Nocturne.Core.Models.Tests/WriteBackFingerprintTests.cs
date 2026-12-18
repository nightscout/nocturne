using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// The fingerprint of an entry and of an activity: every value a user can change counts, and what Nightscout
/// rewrites or stamps as it stores the document does not.
/// </summary>
[Trait("Category", "Unit")]
public class WriteBackFingerprintTests
{
    private static string Entry(string fields) => WriteBackFingerprint.Of(
        JsonSerializer.Deserialize<Entry>($$"""{"date":1764576000000{{(fields.Length > 0 ? "," : "")}}{{fields}}}""")!);

    private static string Activity(string fields, string time = "\"timestamp\":1764576000000") => WriteBackFingerprint.Of(
        JsonSerializer.Deserialize<Activity>($$"""{{{time}}{{(fields.Length > 0 && time.Length > 0 ? "," : "")}}{{fields}}}""")!);

    [Theory]
    [InlineData("\"type\":\"mbg\"", "\"type\":\"cal\"")]
    [InlineData("\"sgv\":120", "\"sgv\":121")]
    [InlineData("\"mgdl\":120", "\"mgdl\":121")]
    [InlineData("\"mbg\":120", "\"mbg\":121")]
    [InlineData("\"direction\":\"Flat\"", "\"direction\":\"SingleUp\"")]
    [InlineData("\"trend\":4", "\"trend\":3")]
    [InlineData("\"trendRate\":0.5", "\"trendRate\":1.5")]
    [InlineData("\"delta\":2", "\"delta\":3")]
    [InlineData("\"noise\":1", "\"noise\":2")]
    [InlineData("\"filtered\":1", "\"filtered\":2")]
    [InlineData("\"unfiltered\":1", "\"unfiltered\":2")]
    [InlineData("\"rssi\":1", "\"rssi\":2")]
    [InlineData("\"slope\":1", "\"slope\":2")]
    [InlineData("\"intercept\":1", "\"intercept\":2")]
    [InlineData("\"scale\":1", "\"scale\":2")]
    [InlineData("\"device\":\"a\"", "\"device\":\"b\"")]
    [InlineData("\"notes\":\"a\"", "\"notes\":\"b\"")]
    [InlineData("\"isValid\":false", "\"isValid\":true")]
    public void A_changed_value_of_an_entry_changes_its_fingerprint(string before, string after)
    {
        Entry(before).Should().NotBe(Entry(after));
        Entry(before).Should().Be(Entry(before));
    }

    [Fact]
    public void Every_value_of_an_entry_has_a_place_of_its_own() =>
        new[] { "sgv", "mgdl", "mbg", "delta", "filtered", "unfiltered", "slope", "intercept", "scale" }
            .Select(field => Entry($"\"{field}\":100")).Should().OnlyHaveUniqueItems();

    [Fact]
    public void The_quality_and_state_of_a_sensor_count()
    {
        var plain = new Entry { Mills = 1, Sgv = 120 };
        string[] all =
        [
            WriteBackFingerprint.Of(plain),
            WriteBackFingerprint.Of(new Entry { Mills = 1, Sgv = 120, Quality = "a" }),
            WriteBackFingerprint.Of(new Entry { Mills = 1, Sgv = 120, SensorStatus = "a" }),
            WriteBackFingerprint.Of(new Entry { Mills = 2, Sgv = 120 }),
        ];

        all.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("\"sgv\":120", "\"sgv\":120.0,\"dateString\":\"2026-12-01T08:00:00Z\",\"sysTime\":\"2026-12-01T08:00:00.000Z\",\"utcOffset\":60")]
    [InlineData("\"type\":\"sgv\"", "\"type\":\"SGV\",\"isValid\":true")]
    public void What_Nightscout_rewrites_in_an_entry_leaves_its_fingerprint(string sent, string stored) =>
        Entry(stored).Should().Be(Entry(sent));

    [Theory]
    [InlineData("\"type\":\"a\"", "\"type\":\"b\"")]
    [InlineData("\"duration\":1", "\"duration\":2")]
    [InlineData("\"description\":\"a\"", "\"description\":\"b\"")]
    [InlineData("\"intensity\":\"a\"", "\"intensity\":\"b\"")]
    [InlineData("\"notes\":\"a\"", "\"notes\":\"b\"")]
    [InlineData("\"enteredBy\":\"a\"", "\"enteredBy\":\"b\"")]
    [InlineData("\"distance\":1", "\"distance\":2")]
    [InlineData("\"distanceUnits\":\"a\"", "\"distanceUnits\":\"b\"")]
    [InlineData("\"energy\":1", "\"energy\":2")]
    [InlineData("\"energyUnits\":\"a\"", "\"energyUnits\":\"b\"")]
    [InlineData("\"name\":\"a\"", "\"name\":\"b\"")]
    [InlineData("\"calories\":1", "\"calories\":2")]
    [InlineData("\"calories\":1", "\"kilojoules\":1")]
    [InlineData("\"calories\":1", "\"calories\":\"1\"")]
    [InlineData("\"laps\":[1,2]", "\"laps\":[2,1]")]
    [InlineData("\"laps\":[1,null]", "\"laps\":[1]")]
    [InlineData("\"zones\":{\"a\":1}", "\"zones\":{\"a\":2}")]
    [InlineData("\"zones\":{\"a\":1}", "\"zones\":{\"b\":1}")]
    [InlineData("\"zones\":{\"a\":null}", "\"zones\":{}")]
    public void A_changed_value_of_an_activity_changes_its_fingerprint(string before, string after) =>
        Activity(before).Should().NotBe(Activity(after));

    [Theory]
    [InlineData("\"calories\":120.50,\"a\":1", "\"a\":1.0,\"calories\":120.5")]
    [InlineData("\"zones\":{\"a\":1,\"b\":[2.0]}", "\"zones\":{\"b\":[2],\"a\":1.0}")]
    [InlineData("\"duration\":30", "\"duration\":30.0,\"gone\":null")]
    [InlineData("\"duration\":30", "\"duration\":30,\"identifier\":\"k\",\"srvModified\":1,\"srvCreated\":1,\"sysTime\":\"t\",\"isValid\":true")]
    [InlineData("\"duration\":30", "\"duration\":30,\"created_at\":\"2026-12-17T08:00:00.000Z\"")]
    public void What_Nightscout_respells_or_stamps_in_an_activity_leaves_its_fingerprint(string sent, string stored) =>
        Activity(stored).Should().Be(Activity(sent));

    [Fact]
    public void An_activity_with_no_time_of_its_own_goes_by_its_created_at() =>
        Activity("\"created_at\":\"2025-12-01T08:00:00.000Z\"", time: "")
            .Should().Be(Activity("\"created_at\":\"2025-12-01T09:00:00+01:00\"", time: ""))
            .And.NotBe(Activity("\"created_at\":\"2025-12-01T08:05:00.000Z\"", time: ""));

    /// <summary>
    /// A row keeps the fingerprint of what was sent and compares every later pull with it, also after an upgrade,
    /// so the fingerprint of a document stays what it was.
    /// </summary>
    [Fact]
    public void An_entrys_fingerprint_stays_what_it_was() =>
        Entry("\"type\":\"sgv\",\"sgv\":120,\"direction\":\"Flat\",\"isValid\":false").Should().Be("46f363dcc6646f5b8e9e4ae9fc7fb7464f9d696c387a7b28a19dc3a92b134f4f");

    /// <inheritdoc cref="An_entrys_fingerprint_stays_what_it_was"/>
    [Fact]
    public void An_activitys_fingerprint_stays_what_it_was() =>
        Activity("\"type\":\"running\",\"duration\":30,\"zones\":{\"z\":null,\"y\":[1.5,null,\"x\"]},\"b\":2,\"a\":true")
            .Should().Be("e2290e2ed576deb890ca151a88afda8a290421f639ec897ae221fd69fd088b42");
}
