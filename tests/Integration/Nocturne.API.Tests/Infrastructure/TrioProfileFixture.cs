using System.Text.Json.Nodes;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Integration.Infrastructure;

internal static class TrioProfileFixture
{
    internal static string Store(string name) => $$"""
        "{{name}}": {
          "dia": 5, "carbs_hr": 17, "delay": 0, "timezone": "Europe/Berlin", "units": "mg/dl",
          "basal": [{ "time": "00:00", "value": 0.9, "timeAsSeconds": 0 }],
          "carbratio": [{ "time": "00:00", "value": 8.3, "timeAsSeconds": 0 }],
          "sens": [{ "time": "00:00", "value": 35, "timeAsSeconds": 0 }],
          "target_low": [{ "time": "00:00", "value": 100, "timeAsSeconds": 0 }],
          "target_high": [{ "time": "00:00", "value": 100, "timeAsSeconds": 0 }]
        }
        """;

    internal static JsonObject Registration(DateTimeOffset at, char token, bool production, string preset, int expiresInDays)
    {
        var profile = JsonNode.Parse($$"""
            {
              "defaultProfile": "default", "units": "mg/dl", "enteredBy": "Trio",
              "store": { {{Store("default")}} },
              "bundleIdentifier": "org.example.trio.{{token}}",
              "teamID": "{{new string(char.ToUpperInvariant(token), 10)}}",
              "deviceToken": "{{new string(token, 64)}}",
              "overridePresets": [{ "name": "{{preset}}", "duration": 45, "percentage": 80, "target": 140 }]
            }
            """)!.AsObject();
        profile["isAPNSProduction"] = production;
        profile["startDate"] = IsoTimestamp.Format(at);
        profile["mills"] = at.ToUnixTimeSeconds() * 1000;
        profile["expirationDate"] = IsoTimestamp.Format(at.AddDays(expiresInDays));
        return profile;
    }
}
