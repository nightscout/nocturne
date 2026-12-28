using System.Text.Json.Nodes;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Battery;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// The <c>upbat</c> property as Nightscout's <c>upbat.js</c> offers it: the recent statuses of each uploader by
/// its uri, the lowest recent battery of each, and the weakest of those.
/// </summary>
/// <remarks>
/// <c>status</c> and <c>notification</c> use the thresholds a Nightscout site has when it sets none. They color
/// a pill in a Nightscout client. The alert engine reads neither.
/// </remarks>
internal static class UploaderBatteryProperty
{
    private const string OpenApsScheme = "openaps://";
    private const int WarnPercent = 30;
    private const int UrgentPercent = 20;
    private const int WarnLevel = 1;
    private const int UrgentLevel = 2;

    /// <param name="statuses">The device statuses to read. Pump-only statuses, which AID systems interleave, are left out.</param>
    /// <param name="now">The time the property is built for, in Unix milliseconds.</param>
    public static Dictionary<string, object> Build(IEnumerable<DeviceStatus> statuses, long now)
    {
        var windowStart = now - UploaderBatterySelection.RecentWindowMinutes * 60_000L;
        var reports = statuses
            .Where(s => s.Uploader?.Battery is not null && s.Mills <= now && s.Mills >= windowStart)
            .Select(s => (Reading: Reading(s), Document: DeviceStatusProperties.Document(s)))
            .OrderByDescending(r => r.Reading.Mills)
            .ToList();
        var devices = reports.GroupBy(r => r.Reading.Device).ToDictionary(g => g.Key, object (g) => Device(g.Key, [.. g]));

        var weakest = UploaderBatterySelection.Select(reports.Select(r => r.Reading), now);
        if (weakest is null)
            return new() { ["display"] = "?%", ["devices"] = devices };

        var upbat = new Dictionary<string, object>
        {
            ["devices"] = devices,
            ["status"] = Notification(weakest) switch { UrgentLevel => "urgent", WarnLevel => "warn", _ => "current" },
            ["min"] = Uploader(reports.First(r => ReferenceEquals(r.Reading, weakest)).Document),
        };
        if (Level(weakest) is { } level)
        {
            upbat["level"] = level;
            upbat["display"] = Display(weakest);
            upbat["displayLine"] = $"Battery: {Display(weakest)}";
        }

        return upbat;
    }

    /// <summary>Writes the fields <c>upbat.js</c> adds to a status's uploader; none for 0% without a voltage.</summary>
    public static void Stamp(JsonObject uploader, DeviceStatus status)
    {
        if (status.Uploader?.Battery is not { } battery)
            return;
        var reading = Reading(status);
        if (Level(reading) is not { } level)
            return;

        uploader["value"] = battery == 0 ? JsonValue.Create(Volts(reading)) : JsonValue.Create(battery);
        if (Volts(reading) is { } volts)
        {
            uploader["voltage"] = volts;
            uploader["voltageDisplay"] = BatteryReading.FormatVoltage(volts);
        }
        uploader["display"] = Display(reading);
        uploader["level"] = level;
        if (Notification(reading) is { } notification)
            uploader["notification"] = notification;
    }

    private static Dictionary<string, object> Device(
        string uri, IReadOnlyList<(BatteryReading Reading, JsonObject Document)> reports)
    {
        var lowest = UploaderBatterySelection.RecentLowest(reports.Select(r => r.Reading));
        return new()
        {
            ["name"] = uri.StartsWith(OpenApsScheme, StringComparison.Ordinal) ? uri[OpenApsScheme.Length..] : uri,
            ["uri"] = uri,
            ["statuses"] = reports.Select(r => new Dictionary<string, object?>
            {
                ["uploader"] = Uploader(r.Document),
                ["created_at"] = r.Document["created_at"]?.DeepClone(),
                ["mills"] = r.Reading.Mills,
                ["_id"] = r.Document["_id"]?.DeepClone(),
            }).ToList(),
            ["min"] = Uploader(reports.First(r => ReferenceEquals(r.Reading, lowest)).Document),
        };
    }

    private static JsonNode Uploader(JsonObject document) => document["uploader"]!.DeepClone();

    /// <summary>Nightscout sets nothing for 0% without a voltage, and falls through to 25 for 0% with one.</summary>
    private static int? Level(BatteryReading reading) =>
        reading.Battery != 0 ? reading.Level
        : Volts(reading) is not null ? 25
        : null;

    private static int? Notification(BatteryReading reading) =>
        Level(reading) is null || reading.Battery > WarnPercent ? null
        : reading.Battery > UrgentPercent ? WarnLevel
        : UrgentLevel;

    // NIGHTSCOUT-COMPAT: upstream shows the symbol only for a status's own isCharging, not for the one Trio sends
    // inside uploader.
    private static string Display(BatteryReading reading) =>
        (reading.Battery == 0 && Volts(reading) is { } volts
            ? BatteryReading.FormatVoltage(volts)
            : $"{reading.Battery}%")
        + (reading.IsCharging ? "⚡" : "");

    /// <summary>The voltage in volts; a value above 1000 is millivolts. Null for none, 0 or one that is not finite.</summary>
    private static double? Volts(BatteryReading reading) =>
        reading.Voltage is not (> 0 and < double.PositiveInfinity) ? null
        : reading.Voltage > 1000 ? reading.Voltage / 1000
        : reading.Voltage;

    private static BatteryReading Reading(DeviceStatus status) =>
        new()
        {
            Device = string.IsNullOrEmpty(status.Device) ? "uploader" : status.Device,
            Battery = status.Uploader!.Battery,
            Voltage = status.Uploader.BatteryVoltage,
            IsCharging = status.ReportedCharging() ?? false,
            Mills = status.Mills,
        };
}
