using System.Text.Json;

namespace Nocturne.Core.Models;

/// <summary>
/// The rules both partial updates of an entry share. A patch whose <c>type</c> is neither a string nor
/// null names no type, so the stored one stays. A null <c>type</c> still clears it to the default.
/// </summary>
public static class EntryTypePatch
{
    public static bool KeepsStoredType(JsonElement patch) =>
        patch.ValueKind == JsonValueKind.Object
        && patch.TryGetProperty("type", out var type)
        && type.ValueKind is not (JsonValueKind.String or JsonValueKind.Null);

    /// <summary>
    /// Takes <c>isCalibration</c> from a patched entry that was a <c>cal</c> and no longer is, unless the patch names
    /// it: every stored <c>cal</c> reads as a calibration, whether or not its uploader said so.
    /// </summary>
    public static void SettleCalibration(Entry patched, string storedType, bool namesIsCalibration)
    {
        if (storedType == "cal" && !string.Equals(patched.Type, storedType, StringComparison.OrdinalIgnoreCase) && !namesIsCalibration)
            patched.IsCalibration = null;
    }
}
