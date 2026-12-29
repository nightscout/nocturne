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
    /// <paramref name="metadata"/> without the length the span was uploaded with, for a span that has another length now:
    /// v1 and v3 serve that length ahead of the span's bounds.
    /// </summary>
    public static Dictionary<string, object>? WithoutUploadedLength(this Dictionary<string, object>? metadata) =>
        metadata?.Where(field => field.Key is not (UploadedDurationKey or UploadedLength.ExactKey))
            .ToDictionary(field => field.Key, field => field.Value);

    /// <summary>
    /// Metadata key for the end, in Unix milliseconds, that a suspension of the pump got although no status says when
    /// the pump resumed: none said suspended for more than a day, or for a while before one said delivering.
    /// </summary>
    /// <remarks>
    /// Only what ends a suspension by the pump statuses writes it (<see cref="MarkExpired"/>), with the end: the folds, their
    /// rebuild, and the delete or move of a suspend or resume. Two read it, through
    /// <see cref="EndedByExpiry"/>. The readers of insulin delivery (<see cref="PumpSuspensions"/>) end such a suspension
    /// at a delivery inside it, as they do an open one, so the end does not lower insulin on board. The fold takes the end for
    /// its own, not a person's. Any other end does not match the value, so nothing has to clear it. A v4 write can
    /// neither set nor remove it (<see cref="WithExpiredEndOf"/>), and a pump mode span is no Nightscout record, so
    /// it is not sent there.
    /// </remarks>
    public const string ExpiredEndKey = "expiredEnd";

    /// <summary>Records under <see cref="ExpiredEndKey"/> that <paramref name="span"/> expired at the end it has.</summary>
    public static void MarkExpired(this StateSpan span)
    {
        if (span.EndMills is { } end)
            (span.Metadata ??= [])[ExpiredEndKey] = end;
    }

    /// <summary>Takes back <see cref="MarkExpired"/>.</summary>
    public static void UnmarkExpired(this StateSpan span) => span.Metadata?.Remove(ExpiredEndKey);

    /// <summary>Whether <see cref="ExpiredEndKey"/> holds the end <paramref name="span"/> has.</summary>
    public static bool EndedByExpiry(this StateSpan span) =>
        span.EndMills is { } end && span.Metadata.TryReadDecimal(ExpiredEndKey) == end;

    /// <summary>
    /// <paramref name="sent"/>, the metadata a client sends for a span, with the <see cref="ExpiredEndKey"/> of
    /// <paramref name="stored"/>, the metadata the span has, in place of its own.
    /// </summary>
    public static Dictionary<string, object>? WithExpiredEndOf(
        this Dictionary<string, object>? sent, IReadOnlyDictionary<string, object>? stored)
    {
        object? held = null;
        stored?.TryGetValue(ExpiredEndKey, out held);
        if (held is null && sent?.ContainsKey(ExpiredEndKey) != true)
            return sent;

        var kept = sent is null ? [] : new Dictionary<string, object>(sent);
        kept.Remove(ExpiredEndKey);
        if (held is not null)
            kept[ExpiredEndKey] = held;
        return kept;
    }

    /// <summary>
    /// The duration a write sent for <paramref name="treatment"/>, now or when it was stored, or null when
    /// it holds one a read computed or that derives from insulin and rate: only a duration a write sent is
    /// kept as uploaded, since a computed one serves whole and must follow its span.
    /// </summary>
    public static double? UploadedDurationOf(Treatment treatment) =>
        treatment.DurationIsSent || treatment.DurationIsUploaded ? treatment.Duration : null;

    /// <summary>Writes the length <see cref="UploadedLength.Keep"/> keeps.</summary>
    public static void KeepUploadedLength(this IDictionary<string, object> metadata, Treatment treatment) =>
        KeptField.CopyInto(metadata, UploadedLength.Keep(null, treatment));

    /// <summary>
    /// Reads <paramref name="key"/> as a <see cref="decimal"/>; returns <see langword="null"/>
    /// if missing, past what a decimal holds, or unparseable. Numeric strings are parsed with
    /// <see cref="CultureInfo.InvariantCulture"/>.
    /// </summary>
    public static decimal? TryReadDecimal(this IDictionary<string, object>? metadata, string key)
    {
        if (metadata is null) return null;
        if (!metadata.TryGetValue(key, out var v) || v is null) return null;
        return CoerceDecimal(v);
    }

    /// <summary>As <see cref="TryReadDecimal"/>, without its fraction; null when no <see cref="int"/> holds it.</summary>
    public static int? TryReadInt32(this IDictionary<string, object>? metadata, string key) =>
        metadata.TryReadInt64(key) is >= int.MinValue and <= int.MaxValue and var value ? (int)value : null;

    /// <summary>As <see cref="TryReadDecimal"/>, without its fraction; null when no <see cref="long"/> holds it.</summary>
    public static long? TryReadInt64(this IDictionary<string, object>? metadata, string key) =>
        metadata.TryReadDecimal(key) is >= long.MinValue and <= long.MaxValue and var value ? (long)value : null;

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

    /// <summary>Just below <see cref="decimal.MaxValue"/>, so that every number up to it converts.</summary>
    private const double LargestDecimal = 7.9e28;

    private static decimal? CoerceDecimal(object v) => v switch
    {
        decimal d => d,
        double dbl when ValueLimits.IsWithin(dbl, LargestDecimal) => dbl.ToDecimal(),
        float f when ValueLimits.IsWithin(f, LargestDecimal) => f.ToDecimal(),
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
