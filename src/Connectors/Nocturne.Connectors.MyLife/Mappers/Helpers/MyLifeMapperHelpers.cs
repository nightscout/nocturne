using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyLife.Configurations.Constants;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.MyLife.Mappers.Helpers;

internal static class MyLifeMapperHelpers
{
    internal static DateTimeOffset FromInstantTicks(long ticks)
    {
        var milliseconds = ticks / 10_000;
        return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
    }

    internal static long ToUnixMilliseconds(long ticks)
    {
        return FromInstantTicks(ticks).ToUnixTimeMilliseconds();
    }

    internal static string BuildEventKey(MyLifeEvent ev)
    {
        var builder = new StringBuilder();
        builder.Append(ev.EventTypeId).Append('|');
        builder.Append(ev.EventDateTime).Append('|');
        if (!string.IsNullOrWhiteSpace(ev.Value))
            builder.Append(ev.Value);

        builder.Append('|');
        if (!string.IsNullOrWhiteSpace(ev.InformationFromDevice))
            builder.Append(ev.InformationFromDevice);

        builder.Append('|');
        if (!string.IsNullOrWhiteSpace(ev.PatientId))
            builder.Append(ev.PatientId);

        builder.Append('|');
        if (!string.IsNullOrWhiteSpace(ev.DeviceId))
            builder.Append(ev.DeviceId);

        builder.Append('|');
        if (ev.IndexOnDevice.HasValue)
            builder.Append(ev.IndexOnDevice.Value);

        builder.Append('|');
        builder.Append(ev.CRC32Checksum);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        // 40 chars to fix the length limit
        return Convert.ToHexString(hash).ToLowerInvariant()[..40];
    }

    /// <remarks>Not under <see cref="BuildEventKey"/>, which holds the amount as mylife sent it.</remarks>
    internal static FeedRecord ServedRecordOf(string feed, MyLifeEvent ev, bool isUnread) => new(
        UnreadRecord.KeyOf(feed, ev.EventTypeId, ev.EventDateTime),
        ToUnixMilliseconds(ev.EventDateTime).ToUtcDateTime(),
        isUnread);

    /// <summary>
    ///     The events of a feed that mylife marks as deleted, of any age, which are no longer missing. One it replaced
    ///     by a live event of the same type and time is not here, since that event decides.
    /// </summary>
    internal static IEnumerable<FeedRecord> DeletedRecordsOf(string feed, IEnumerable<MyLifeEvent> events)
    {
        var byDeleted = events.ToLookup(ev => ev.Deleted, ev => ServedRecordOf(feed, ev, isUnread: false));
        var live = byDeleted[false].Select(record => record.Key).ToHashSet(StringComparer.Ordinal);
        return byDeleted[true].Where(record => !live.Contains(record.Key));
    }

    internal static bool IsBatteryRemovedIndication(JsonElement? info)
    {
        if (info == null)
            return false;

        if (!info.Value.TryGetProperty(MyLifeJsonKeys.Key, out var element))
            return false;

        if (element.ValueKind != JsonValueKind.String)
            return false;

        var value = element.GetString();
        if (string.IsNullOrWhiteSpace(value))
            return false;

        return string.Equals(
            value,
            MyLifeJsonKeys.IndicationBatteryRemoved,
            StringComparison.OrdinalIgnoreCase
        );
    }

    internal static JsonElement? ParseInfo(string? info)
    {
        if (string.IsNullOrWhiteSpace(info))
            return null;

        try
        {
            var root = JsonDocument.Parse(info).RootElement;
            return root.ValueKind == JsonValueKind.Object ? root : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static bool TryGetInfoDouble(JsonElement? info, string name, out double value)
    {
        value = 0;
        if (info == null)
            return false;

        if (!info.Value.TryGetProperty(name, out var element))
            return false;

        return element.ValueKind switch
        {
            JsonValueKind.String => SourceNumber.TryParse(element.GetString(), out value),
            JsonValueKind.Number => element.TryGetDouble(out value) && double.IsFinite(value),
            _ => false,
        };
    }

    internal static bool TryGetInfoBool(JsonElement? info, string name)
    {
        if (info == null)
            return false;

        if (!info.Value.TryGetProperty(name, out var element))
            return false;

        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
        }

        if (element.ValueKind != JsonValueKind.String)
            return false;
        var value = element.GetString();
        return string.Equals(value, MyLifeBooleanStrings.True, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsCalculatedBolus(JsonElement? info)
    {
        if (info == null)
            return false;

        if (TryGetInfoBool(info, MyLifeJsonKeys.BolusIsCalculated))
            return true;

        if (TryGetInfoDouble(info, MyLifeJsonKeys.CalcCarbs, out var carbs) && carbs > 0)
            return true;

        return TryGetInfoDouble(info, MyLifeJsonKeys.SuggestedMealBolus, out var suggested)
            && suggested > 0;
    }

    /// <summary>
    ///     The carbs of a bolus, from the first of the names mylife gives them that holds a value. One
    ///     that holds a text that is no number is unknown: a later name does not stand in for it.
    /// </summary>
    internal static double? ResolveBolusCarbs(JsonElement? info)
    {
        foreach (var name in BolusCarbNames)
        {
            if (TryGetInfoDouble(info, name, out var carbs))
                return carbs;

            if (HoldsText(info, name))
                return null;
        }

        return null;
    }

    internal static readonly string[] BolusCarbNames =
        [MyLifeJsonKeys.CalcCarbs, MyLifeJsonKeys.Carbs, MyLifeJsonKeys.CalcCarb];

    /// <summary>Whether the field holds a text, so that one no number can be read from is unknown and not absent.</summary>
    internal static bool HoldsText(JsonElement? info, string name) =>
        info is { } element
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString());

    /// <summary>Whether the field was sent with a value, readable or not.</summary>
    internal static bool IsSent(JsonElement? info, string name) =>
        HoldsText(info, name)
        || (info is { } element && element.TryGetProperty(name, out var value)
            && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.String));
}
