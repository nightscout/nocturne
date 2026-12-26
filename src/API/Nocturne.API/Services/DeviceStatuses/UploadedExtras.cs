using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.DeviceStatuses;

/// <summary>
/// The keys an <c>openaps</c>, <c>pump</c> or <c>uploader</c> object holds beyond the ones the typed
/// models name, kept in the snapshot's <c>additional_properties</c> because no typed column holds them. The
/// modelled fields no column holds either (<see cref="OpenApsIobData.Activity"/>, the pump's
/// <see cref="PumpStatus.Serial"/>, ...) are stored the same way and restored to their properties. For
/// <c>openaps</c> and <c>pump</c> the stored object carries the top-level unknown keys, and the unknown keys
/// of a nested object under that object's own (modelled) name, so the two cannot collide. The uploader's
/// unknown keys are stored flat, beside markers for what its columns do not say: an uploader sent as a bare string or
/// as null, the uploader's own battery when a top-level <c>uploaderBattery</c> was sent beside it, and where
/// <c>isCharging</c> was sent.
/// </summary>
/// <remarks>
/// <c>openaps.suggested</c> and <c>openaps.enacted</c> are not here: their JSON columns already
/// hold every key of those objects.
/// </remarks>
internal static class UploadedExtras
{
    private const string OpenApsKey = ApsStoredColumns.OpenApsExtrasKey;
    private const string PumpKey = PumpStoredColumns.PumpExtrasKey;
    private const string UploaderStringKey = "uploaded:uploader-string";
    private const string UploaderNullKey = "uploaded:uploader-null";
    private const string UploaderBatteryKey = "uploaded:uploader-battery";
    private const string UploaderChargingKey = "uploaded:uploader-charging";
    private const string OnlyUploaderChargingKey = "uploaded:only-uploader-charging";
    private static readonly string[] UploaderMarkers =
        [UploaderStringKey, UploaderNullKey, UploaderBatteryKey, UploaderChargingKey, OnlyUploaderChargingKey];
    private const string IobName = ApsStoredColumns.IobName;
    private const string BatteryName = "battery";
    private const string StatusName = PumpStoredColumns.StatusName;
    private const string SerialName = "serial";
    private const string SuspendedName = PumpStatus.SuspendedKey;
    private const string ActivityName = ApsStoredColumns.ActivityName;
    private const string TimeName = ApsStoredColumns.TimeName;
    private const string TimestampName = ApsStoredColumns.TimestampName;
    private const string MillsName = "mills";
    private const string BasalIobName = "basaliob";

    public static Dictionary<string, object?>? OfOpenAps(OpenApsStatus openAps) =>
        Wrap(OpenApsKey, Pack(openAps.ExtensionData, (IobName, With(
            openAps.Iob?.ExtensionData,
            (ActivityName, openAps.Iob?.Activity),
            (TimeName, openAps.Iob?.Time),
            (TimestampName, openAps.Iob?.Timestamp),
            (MillsName, openAps.Iob?.Mills)))));

    public static void RestoreOpenAps(OpenApsStatus openAps, Dictionary<string, object?>? stored)
    {
        var (top, nested) = Unpack(stored, OpenApsKey, IobName);
        openAps.ExtensionData = top;
        if (nested[IobName] is { } iob)
        {
            openAps.Iob ??= new OpenApsIobData();
            openAps.Iob.Activity = TakeDouble(iob, ActivityName);
            openAps.Iob.Time = TakeString(iob, TimeName);
            openAps.Iob.Timestamp = TakeString(iob, TimestampName);
            openAps.Iob.Mills = TakeLong(iob, MillsName);
            openAps.Iob.ExtensionData = iob.Count > 0 ? iob : null;
        }
    }

    /// <summary>
    /// The uploader's own keys, flat, plus the markers of how it was sent. The snapshot's name holds a bare string,
    /// its battery holds <see cref="DeviceStatus.ReportedUploaderBattery"/>, and its charging value is
    /// <see cref="DeviceStatus.ReportedCharging"/>: beside a top-level value the uploader's own is kept here, and a marker
    /// records that there was no top-level one.
    /// </summary>
    public static Dictionary<string, object?>? OfUploader(DeviceStatus status)
    {
        if (status.Uploader is not { } uploader)
            return null;
        var stored = uploader.ExtensionData?.ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value) ?? [];
        if (uploader.SentAsName)
            stored[UploaderStringKey] = true;
        if (uploader.SentAsNull)
            stored[UploaderNullKey] = true;
        if (status.UploaderBattery is not null)
            stored[UploaderBatteryKey] = uploader.Battery;
        if (status.IsCharging is not null)
            stored[UploaderChargingKey] = uploader.IsCharging;
        else if (uploader.IsCharging is not null)
            stored[OnlyUploaderChargingKey] = true;
        return stored.Count > 0 ? stored : null;
    }

    /// <summary>
    /// Restores the uploader of <paramref name="status"/>, which holds the snapshot's columns, to how it was sent.
    /// A row stored without the charging markers does not say where its value was sent, so it keeps it in both places.
    /// </summary>
    public static void RestoreUploader(DeviceStatus status, Dictionary<string, object?>? stored)
    {
        if (status.Uploader is not { } uploader)
            return;
        var extras = stored?
            .Where(kvp => !UploaderMarkers.Contains(kvp.Key))
            .ToDictionary(kvp => kvp.Key, kvp => JsonSerializer.SerializeToElement(kvp.Value));
        uploader.ExtensionData = extras is { Count: > 0 } ? extras : null;
        uploader.SentAsName = stored?.ContainsKey(UploaderStringKey) == true;
        // A v4 edit can give a battery to an uploader that was sent as null.
        uploader.SentAsNull = stored?.ContainsKey(UploaderNullKey) == true
            && (uploader.Battery is null || stored.ContainsKey(UploaderBatteryKey));
        if (stored?.TryGetValue(UploaderBatteryKey, out var ownBattery) == true)
        {
            status.UploaderBattery = uploader.Battery;
            uploader.Battery = JsonSerializer.SerializeToElement(ownBattery) is { ValueKind: JsonValueKind.Number } sent
                && sent.TryGetInt32(out var battery)
                    ? battery
                    : null;
        }

        if (stored?.ContainsKey(OnlyUploaderChargingKey) == true)
            status.IsCharging = null;
        if (stored?.TryGetValue(UploaderChargingKey, out var ownCharging) == true)
        {
            uploader.IsCharging = JsonSerializer.SerializeToElement(ownCharging).ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
        }
    }

    /// <summary>
    /// <see cref="PumpStatus.Extended"/> is stored flat in the same column, so the unknown keys
    /// go under a key of their own. The snapshot's one suspended value came from <c>pump.suspended</c> when
    /// <c>pump.status.suspended</c> is not set, so an uploader that sends both has the second kept here too.
    /// </summary>
    public static Dictionary<string, object?>? OfPump(PumpStatus pump)
    {
        var extras = Wrap(PumpKey, Pack(
            With(pump.ExtensionData, (SerialName, pump.Serial)),
            (BatteryName, pump.Battery?.ExtensionData),
            (StatusName, With(
                pump.Status?.ExtensionData,
                (SuspendedName, pump.ExtensionData?.ContainsKey(SuspendedName) == true ? pump.Status?.Suspended : null))),
            (IobName, With(
                pump.Iob?.ExtensionData,
                (BasalIobName, pump.Iob?.BasalIob),
                (TimestampName, pump.Iob?.Timestamp)))));
        if (pump.Extended is not { Count: > 0 })
            return extras;

        var stored = pump.Extended.ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value);
        if (extras is not null)
            stored[PumpKey] = extras[PumpKey];
        return stored;
    }

    public static void RestorePump(PumpStatus pump, Dictionary<string, object?>? stored)
    {
        var (top, nested) = Unpack(stored, PumpKey, BatteryName, StatusName, IobName);
        pump.Serial = top is null ? null : TakeString(top, SerialName);
        pump.ExtensionData = top is { Count: > 0 } ? top : null;
        if (nested[BatteryName] is { } battery)
        {
            pump.Battery ??= new PumpBattery();
            pump.Battery.ExtensionData = battery;
        }

        if (nested[StatusName] is { } status)
        {
            pump.Status ??= new PumpStatusDetails();
            pump.Status.ExtensionData = status;
        }

        RestoreSuspended(pump);

        if (nested[IobName] is { } iob)
        {
            pump.Iob ??= new PumpIob();
            pump.Iob.BasalIob = TakeDouble(iob, BasalIobName);
            pump.Iob.Timestamp = TakeString(iob, TimestampName);
            pump.Iob.ExtensionData = iob.Count > 0 ? iob : null;
        }

        var extended = stored?
            .Where(kvp => kvp.Key != PumpKey)
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value ?? (object)string.Empty);
        pump.Extended = extended is { Count: > 0 } ? extended : null;
    }

    /// <summary>
    /// Takes the suspended value out of <c>pump.status</c> when the uploader sent it only as <c>pump.suspended</c>,
    /// and the status with it when that held nothing else. A value that is not the one sent was changed since, and stays.
    /// </summary>
    private static void RestoreSuspended(PumpStatus pump)
    {
        if (pump.Status is not { } status || pump.ExtensionData?.ContainsKey(SuspendedName) != true)
            return;
        if (status.ExtensionData?.Remove(SuspendedName) == true)
        {
            if (status.ExtensionData.Count == 0)
                status.ExtensionData = null;
            return;
        }

        var stored = status.Suspended;
        status.Suspended = null;
        if (pump.ReportedSuspended() != stored)
            status.Suspended = stored;
        else if (status is { Status: null, Bolusing: null, ExtensionData: null })
            pump.Status = null;
    }

    /// <summary>
    /// <paramref name="stored"/>, the extras <see cref="OfPump"/> made, with the pump's IOB time replaced by
    /// what <paramref name="rewrite"/> returns for it; <paramref name="stored"/> itself when it holds no IOB
    /// time or <paramref name="rewrite"/> returns null.
    /// </summary>
    public static Dictionary<string, object?>? WithPumpIobTimestamp(
        Dictionary<string, object?>? stored, Func<string, string?> rewrite)
    {
        if (stored is null || !stored.TryGetValue(PumpKey, out var value) || value is null
            || JsonSerializer.SerializeToNode(value) is not JsonObject pump
            || pump[IobName] is not JsonObject iob
            || iob[TimestampName] is not JsonValue time || !time.TryGetValue<string>(out var timestamp)
            || rewrite(timestamp) is not { } rewritten)
            return stored;

        iob[TimestampName] = rewritten;
        return new Dictionary<string, object?>(stored) { [PumpKey] = pump };
    }

    private static Dictionary<string, JsonElement>? With(
        Dictionary<string, JsonElement>? data,
        params (string Name, object? Value)[] modelled)
    {
        var merged = data is null ? [] : new Dictionary<string, JsonElement>(data);
        foreach (var (name, value) in modelled)
        {
            if (value is not null)
                merged[name] = JsonSerializer.SerializeToElement(value);
        }

        return merged.Count > 0 ? merged : null;
    }

    private static double? TakeDouble(Dictionary<string, JsonElement> data, string name)
    {
        if (!data.TryGetValue(name, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDouble(out var number))
            return null;
        data.Remove(name);
        return number;
    }

    private static long? TakeLong(Dictionary<string, JsonElement> data, string name)
    {
        if (!data.TryGetValue(name, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var number))
            return null;
        data.Remove(name);
        return number;
    }

    private static string? TakeString(Dictionary<string, JsonElement> data, string name)
    {
        if (!data.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        data.Remove(name);
        return value.GetString();
    }

    private static JsonObject? Pack(
        Dictionary<string, JsonElement>? top,
        params (string Name, Dictionary<string, JsonElement>? Data)[] nested)
    {
        var packed = new JsonObject();
        foreach (var (name, data) in nested)
        {
            if (data is { Count: > 0 })
                packed[name] = JsonSerializer.SerializeToNode(data);
        }

        foreach (var (key, value) in top ?? [])
            packed[key] = JsonNode.Parse(value.GetRawText());

        return packed.Count > 0 ? packed : null;
    }

    private static Dictionary<string, object?>? Wrap(string key, JsonObject? packed) =>
        packed is null ? null : new Dictionary<string, object?> { [key] = packed };

    private static (Dictionary<string, JsonElement>? Top, Dictionary<string, Dictionary<string, JsonElement>?> Nested) Unpack(
        Dictionary<string, object?>? stored, string key, params string[] nestedNames)
    {
        var nested = nestedNames.ToDictionary(name => name, _ => (Dictionary<string, JsonElement>?)null);
        if (stored is null || !stored.TryGetValue(key, out var value) || value is null)
            return (null, nested);

        var element = JsonSerializer.SerializeToElement(value);
        if (element.ValueKind != JsonValueKind.Object)
            return (null, nested);

        var top = new Dictionary<string, JsonElement>();
        foreach (var property in element.EnumerateObject())
        {
            if (nested.ContainsKey(property.Name) && property.Value.ValueKind == JsonValueKind.Object)
                nested[property.Name] = property.Value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
            else
                top[property.Name] = property.Value.Clone();
        }

        return (top.Count > 0 ? top : null, nested);
    }
}
