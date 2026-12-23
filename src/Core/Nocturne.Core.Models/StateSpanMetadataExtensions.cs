using System.Globalization;
using System.Text.Json;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Models;

/// <summary>
/// Helpers for reading typed values from <see cref="StateSpan.Metadata"/>, which round-trips
/// through JSONB and may surface as boxed CLR values, <see cref="JsonElement"/>, or strings
/// depending on which path populated the dictionary.
/// </summary>
/// <remarks>
/// Centralised so any consumer of <c>StateSpan.Metadata</c> reads it consistently. The
/// alternative — each call site writing its own switch — drifts: one site forgets
/// <c>JsonElement</c>, another forgets non-finite-double guarding, and metadata reads
/// silently disagree across the codebase.
/// </remarks>
public static class StateSpanMetadataExtensions
{
    /// <summary>
    /// The name a person or an app gave the span: the first of the metadata's <c>name</c> (a device status
    /// override), <c>reason</c> (a treatment) and <c>reasonDisplay</c> that is not a default one
    /// (<see cref="AdjustmentIdentity.PresetName"/>). Null when none is.
    /// </summary>
    public static string? GivenName(this IDictionary<string, object>? metadata) =>
        ((string[])["name", "reason", "reasonDisplay"])
            .Select(key => metadata.TryReadString(key))
            .FirstOrDefault(value => AdjustmentIdentity.PresetName(value) is not null);

    /// <summary>
    /// Metadata key naming the Nightscout collection an <see cref="StateSpanCategory.Override"/>
    /// span was decomposed from: <see cref="TreatmentsCollection"/> or <see cref="DeviceStatusCollection"/>.
    /// </summary>
    public const string CollectionKey = "collection";

    /// <summary>A "Temporary Override" treatment.</summary>
    public const string TreatmentsCollection = "treatments";

    /// <summary>The JSON a span's metadata contains when <see cref="IsFromTreatment"/>, for a database containment test.</summary>
    public const string TreatmentsCollectionJson = $$"""{"{{CollectionKey}}":"{{TreatmentsCollection}}"}""";

    /// <summary>A devicestatus <c>override</c>.</summary>
    public const string DeviceStatusCollection = "devicestatus";

    /// <summary>
    /// Metadata key for the treatment's <c>utcOffset</c>, which the treatment decomposer writes on every
    /// span it writes and no connector writes, so its presence marks a span written from a treatment.
    /// </summary>
    public const string UtcOffsetKey = "utcOffset";

    /// <summary>The key a connector keeps the source of a span under when it writes the span as its own.</summary>
    public const string OriginSourceKey = "originSource";

    /// <summary>Metadata key naming the profile a <see cref="StateSpanCategory.Profile"/> span switched to.</summary>
    public const string ProfileNameKey = "profileName";

    /// <summary>
    /// Metadata key for the <c>duration</c> in minutes an override, temporary target or profile switch
    /// was uploaded with, served verbatim as Nightscout does: an open-ended Loop override is uploaded
    /// with no duration and must be served with none, since NightscoutKit reads any numeric duration
    /// as a finite override.
    /// </summary>
    public const string UploadedDurationKey = "duration";

    /// <summary>
    /// The duration a write sent for <paramref name="treatment"/>, now or when it was stored, or null when
    /// it holds one a read computed or that derives from insulin and rate: only a duration a write sent is
    /// kept as uploaded, since a computed one serves whole and must follow its span.
    /// </summary>
    public static double? UploadedDurationOf(Treatment treatment) =>
        treatment.DurationIsSent || treatment.DurationIsUploaded ? treatment.Duration : null;

    /// <summary>Writes <see cref="UploadedDurationOf"/> under <see cref="UploadedDurationKey"/>, when there is one.</summary>
    public static void KeepUploadedDuration(this IDictionary<string, object> metadata, Treatment treatment)
    {
        if (UploadedDurationOf(treatment) is { } duration)
            metadata[UploadedDurationKey] = duration;
    }

    /// <summary>
    /// Reads <paramref name="key"/> as a <see cref="decimal"/>; returns <see langword="null"/>
    /// if missing, non-finite, or unparseable. Numeric strings are parsed with
    /// <see cref="CultureInfo.InvariantCulture"/>.
    /// </summary>
    public static decimal? TryReadDecimal(this IDictionary<string, object>? metadata, string key)
    {
        if (metadata is null) return null;
        if (!metadata.TryGetValue(key, out var v) || v is null) return null;
        return CoerceDecimal(v);
    }

    /// <summary>
    /// Reads <paramref name="key"/> as a <see cref="double"/> with every digit it was stored with, by
    /// <see cref="SourceNumber.Of"/>; returns <see langword="null"/> if missing or no number.
    /// </summary>
    public static double? TryReadDouble(this IDictionary<string, object>? metadata, string key) =>
        metadata is not null && metadata.TryGetValue(key, out var value) ? SourceNumber.Of(value) : null;

    /// <summary>
    /// Reads <paramref name="key"/> as a <see cref="string"/>; returns <see langword="null"/>
    /// if missing or not a string-typed value. No coercion: a numeric metadata value will
    /// not be ToString'd here.
    /// </summary>
    public static string? TryReadString(this IDictionary<string, object>? metadata, string key)
    {
        if (metadata is null) return null;
        if (!metadata.TryGetValue(key, out var v) || v is null) return null;
        return v switch
        {
            string s => s,
            JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString(),
            _ => null,
        };
    }

    /// <summary>Whether a metadata value is a boolean true, as written or as read back from JSON.</summary>
    public static bool IsTrue(object? value) => value is true or JsonElement { ValueKind: JsonValueKind.True };

    /// <summary>Whether <see cref="CollectionKey"/> says the span was decomposed from a devicestatus <c>override</c>.</summary>
    public static bool IsFromDeviceStatus(this IDictionary<string, object>? metadata) =>
        metadata.TryReadString(CollectionKey) == DeviceStatusCollection;

    /// <summary>Whether <see cref="CollectionKey"/> says the span was decomposed from a "Temporary Override" treatment.</summary>
    public static bool IsFromTreatment(this IDictionary<string, object>? metadata) =>
        metadata.TryReadString(CollectionKey) == TreatmentsCollection;

    /// <summary>
    /// Whether two <see cref="StateSpanCategory.Override"/> spans are Loop's two records of one
    /// override, a "Temporary Override" treatment and a devicestatus snapshot, so neither ends the
    /// other: <see cref="IsSamePresetAs"/>. Two records of one collection never match, nor does a
    /// record without <see cref="CollectionKey"/>.
    /// </summary>
    public static bool IsSameOverrideAs(
        this IDictionary<string, object>? metadata, IDictionary<string, object>? other) =>
        metadata is not null && other is not null
        && AreTreatmentAndDeviceStatus(metadata, other)
        && metadata.IsSamePresetAs(other);

    /// <summary>
    /// Whether two override, temporary target or profile spans name one preset: by name when either
    /// has one, else by scale factor. Missing metadata reads as an unnamed preset at 100%.
    /// </summary>
    public static bool IsSamePresetAs(
        this IDictionary<string, object>? metadata, IDictionary<string, object>? other)
    {
        if (metadata is null && other is null)
            return true;

        metadata ??= new Dictionary<string, object>();
        other ??= new Dictionary<string, object>();

        var names = PresetNames(metadata);
        var otherNames = PresetNames(other);
        if (names.Count == 0 && otherNames.Count == 0)
            return metadata.OverrideScaleFactor() == other.OverrideScaleFactor();

        return names.Overlaps(otherNames);
    }

    /// <summary>
    /// Devicestatus <c>multiplier</c> or treatment <c>insulinNeedsScaleFactor</c>. Loop omits it at 100%.
    /// </summary>
    public static decimal OverrideScaleFactor(this IDictionary<string, object> metadata) =>
        metadata.TryReadDecimal("multiplier") ?? metadata.TryReadDecimal("insulinNeedsScaleFactor") ?? 1m;

    private static bool AreTreatmentAndDeviceStatus(
        IDictionary<string, object> metadata, IDictionary<string, object> other) =>
        (metadata.IsFromTreatment() && other.IsFromDeviceStatus())
        || (metadata.IsFromDeviceStatus() && other.IsFromTreatment());

    private static HashSet<string> PresetNames(IDictionary<string, object> metadata)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (metadata.ContainsKey(ProfileNameKey))
        {
            if (metadata.TryReadString(ProfileNameKey) is { Length: > 0 } profileName)
                names.Add(profileName);
        }
        else if (metadata.ContainsKey("name"))
        {
            if (metadata.TryReadString("name") is { Length: > 0 } name)
                names.Add(name);
        }
        else if (metadata.TryReadString("reason") is { Length: > 0 } reason)
        {
            names.Add(reason);
            // Loop prefixes a treatment reason with the preset symbol, at most two characters.
            if (reason.IndexOf(' ') is var space and > 0
                && space + 1 < reason.Length
                && new StringInfo(reason[..space]).LengthInTextElements <= 2)
                names.Add(reason[(space + 1)..]);
        }

        return names;
    }

    private static decimal? CoerceDecimal(object v) => v switch
    {
        decimal d => d,
        double dbl when double.IsFinite(dbl) => dbl.ToDecimal(),
        float f when float.IsFinite(f) => f.ToDecimal(),
        int i => i,
        long l => l,
        string s when decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) => p,
        JsonElement je => CoerceDecimal(je),
        _ => null,
    };

    private static decimal? CoerceDecimal(JsonElement je) => je.ValueKind switch
    {
        JsonValueKind.Number when je.TryGetDecimal(out var dec) => dec,
        JsonValueKind.String when decimal.TryParse(
            je.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null,
    };
}
