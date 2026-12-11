using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Configuration;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// What Trio uploads for caregiver apps binds to the typed registration and comes back on the legacy profile
/// document exactly as Trio wrote it, which is how LoopFollow reads it.
/// </summary>
public class RemoteControlRegistrationJsonTests
{
    /// <summary>Trio's output, as its encoder writes it: optional fields left out, <c>paused</c> only when true.</summary>
    private const string TrioFields = """
        {
          "bundleIdentifier": "",
          "deviceToken": "",
          "expirationDate": "2027-03-01T10:00:00.000Z",
          "isAPNSProduction": false,
          "overridePresets": [
            { "duration": 60, "name": "Exercise", "percentage": 80, "target": 140 },
            { "name": "Sick", "percentage": 120 }
          ],
          "profileEditLimits": {
            "basalMinimum": 0.05, "basalRates": [0.05, 0.1, 0.15],
            "carbRatio": { "max": 99, "min": 1, "step": 0.1 },
            "maxBasal": 3, "maxSegments": 48,
            "segmentSeconds": 1800,
            "sensitivity": { "max": 540, "min": 9, "step": 1 },
            "target": { "max": 180, "min": 72, "step": 1 },
            "units": "mg/dL"
          },
          "remoteCommands": ["bolus", "tempTarget", "override", "meal", "profileSwitch"],
          "scheduledSwitches": [
            { "id": "5C1A6A8E-0000-4000-8000-000000000001", "paused": true, "profile": "Weekend", "time": 0, "weekday": 7 },
            { "id": "5C1A6A8E-0000-4000-8000-000000000002", "profile": "Default", "time": 28800, "weekday": 2 }
          ],
          "scheduledSwitchesFingerprint": "f1ngerpr1nt",
          "teamID": "ABCDE12345",
          "profileFingerprints": { "Default": "a1b2c3d4e5f60718" }
        }
        """;

    private static RemoteControlRegistration Bind(string json) =>
        JsonSerializer.Deserialize<RemoteControlRegistration>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private static JsonObject WithWatchToken() =>
        JsonNode.Parse(TrioFields)!.AsObject() is var fields
            ? new JsonObject(fields.Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone()))
                .Append(KeyValuePair.Create<string, JsonNode?>("extraFields", new JsonObject { ["watchDeviceToken"] = "fake-watch-token" })))
            : throw new InvalidOperationException();

    [Fact]
    public void TriosOutput_IsServedOnTheProfileDocumentAsTrioWroteIt()
    {
        var registration = Bind(WithWatchToken().ToJsonString());
        var profile = new Profile { Id = "doc", DefaultProfile = "Default" };

        ProfileUploaderFields.Overlay(profile, registration);
        var served = JsonNode.Parse(JsonSerializer.Serialize(profile, NightscoutJsonOptions.Create()))!.AsObject();

        foreach (var (key, value) in JsonNode.Parse(TrioFields)!.AsObject())
        {
            served.ContainsKey(key).Should().BeTrue($"{key} was uploaded");
            JsonNode.DeepEquals(served[key], value).Should().BeTrue(
                $"{key} is served as uploaded, not as {served[key]?.ToJsonString()}");
        }

        served["watchDeviceToken"]!.GetValue<string>().Should().Be("fake-watch-token");
        served["scheduledSwitches"]![1]!.AsObject().ContainsKey("paused").Should().BeFalse("Trio leaves out a false paused");
    }

    [Fact]
    public void TheRegistration_RoundTripsThroughItsOwnShape()
    {
        var registration = Bind(WithWatchToken().ToJsonString());

        var written = JsonNode.Parse(JsonSerializer.Serialize(registration, new JsonSerializerOptions(JsonSerializerDefaults.Web)))!.AsObject();

        foreach (var (key, value) in WithWatchToken())
            JsonNode.DeepEquals(written[key], value).Should().BeTrue($"{key} is written back as {written[key]?.ToJsonString()}");
        registration.ExpirationDate.Should().Be(new DateTimeOffset(2027, 3, 1, 10, 0, 0, TimeSpan.Zero));
        registration.TeamId.Should().Be("ABCDE12345");
    }

    [Fact]
    public void AFieldALaterBuildAddsInsideANestedPart_IsKept()
    {
        var registration = Bind("""
            {
              "deviceToken": "fake-token", "bundleIdentifier": "org.example.Trio", "isAPNSProduction": true,
              "overridePresets": [{ "name": "Run", "percentage": 50, "smbMinutes": 15 }],
              "scheduledSwitches": [{ "id": "A1", "profile": "Night", "weekday": 1, "time": 79200, "note": "late" }],
              "profileEditLimits": {
                "units": "mmol/L", "maxBasal": 2.5, "basalRates": [], "maxSegments": 24, "segmentSeconds": 3600,
                "carbRatio": { "min": 1, "max": 50, "step": 0.5, "unit": "g/U" }
              }
            }
            """);

        var element = RemoteControlRegistrationJson.Element(registration.OverridePresets)!.Value;
        element[0].GetProperty("smbMinutes").GetInt32().Should().Be(15);
        RemoteControlRegistrationJson.Element(registration.ScheduledSwitches)!.Value[0].GetProperty("note").GetString()
            .Should().Be("late");
        RemoteControlRegistrationJson.Element(registration.ProfileEditLimits)!.Value
            .GetProperty("carbRatio").GetProperty("unit").GetString().Should().Be("g/U");
    }

    [Fact]
    public void ABodyWithoutTheToken_IsRefusedAtBinding()
    {
        var bind = () => Bind("""{ "bundleIdentifier": "org.example.Trio", "isAPNSProduction": true }""");

        bind.Should().Throw<JsonException>();
    }

    [Fact]
    public void AnExpirationDateThatIsNotATimestamp_IsRefusedAtBinding()
    {
        var bind = () => Bind("""
            { "deviceToken": "", "bundleIdentifier": "", "isAPNSProduction": true, "expirationDate": "soon" }
            """);

        bind.Should().Throw<JsonException>();
    }
}
