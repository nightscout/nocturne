using System.Text.Json;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// What an <see cref="ApsSnapshot"/> stores in its JSON columns and its additional properties: the
/// freshest OpenAPS command, and the time its own COB or IOB was computed, which Nightscout reports as
/// the reading's <c>mills</c> and which can differ from the time the status was uploaded.
/// </summary>
public static class ApsStoredColumns
{
    /// <summary>The key of the additional property that holds the <c>openaps</c> keys no column holds.</summary>
    public const string OpenApsExtrasKey = "uploaded:openaps";

    public const string IobName = "iob";
    public const string TimeName = "time";
    public const string TimestampName = "timestamp";
    public const string ActivityName = "activity";

    /// <summary>
    /// Uploaders re-send the last enacted command with every status while the loop holds a temp
    /// basal, so the later of enacted and suggested is the current one. Enacted wins a tie, and
    /// wins when neither timestamp parses.
    /// </summary>
    public static OpenApsSuggested? FreshestCommand(OpenApsStatus openAps)
    {
        if (openAps.Enacted is null || openAps.Suggested is null)
            return openAps.Enacted ?? openAps.Suggested;

        var enactedTime = UploaderTimestamp.ParseUtcDateTime(openAps.Enacted.Timestamp);
        var suggestedTime = UploaderTimestamp.ParseUtcDateTime(openAps.Suggested.Timestamp);
        var suggestedIsLater = enactedTime is null ? suggestedTime is not null : suggestedTime > enactedTime;
        return suggestedIsLater ? openAps.Suggested : openAps.Enacted;
    }

    /// <summary>
    /// The freshest OpenAPS command <paramref name="aps"/> stores (<see cref="FreshestCommand"/>),
    /// the one its eventual glucose was read from; null when it stores none, or a command that does
    /// not parse, since then which one is freshest is not known.
    /// </summary>
    public static OpenApsSuggested? StoredFreshestCommand(ApsSnapshot aps)
    {
        var suggested = Read<OpenApsSuggested>(aps.SuggestedJson);
        var enacted = Read<OpenApsEnacted>(aps.EnactedJson);
        var unreadable = (suggested is null && !string.IsNullOrEmpty(aps.SuggestedJson))
            || (enacted is null && !string.IsNullOrEmpty(aps.EnactedJson));
        return unreadable
            ? null
            : FreshestCommand(new OpenApsStatus { Suggested = suggested, Enacted = enacted });
    }

    /// <summary>
    /// The COB <paramref name="aps"/> reports and when its device computed it, as Nightscout reads a
    /// device status: Loop's <c>cob</c>, or the COB of the newer stored OpenAPS command that carries
    /// one, <c>suggested</c> winning a tie. A command without a timestamp is dated by the status.
    /// Null where there is no COB to report.
    /// </summary>
    /// <remarks>
    /// A snapshot that stores no OpenAPS command reports its <see cref="ApsSnapshot.Cob"/>, which a
    /// native v4 upload sets with no command to carry it. A snapshot that stores a command reports
    /// only the command's COB, so an <c>openaps.cob</c> beside commands that hold none is not read.
    /// </remarks>
    public static (double Cob, long Mills)? DeviceCob(ApsSnapshot aps)
    {
        var statusMills = aps.Timestamp.ToMills();
        if (aps.AidAlgorithm == AidAlgorithm.Loop)
            return aps.Cob is { } loopCob
                ? (loopCob, ToMills(Read<LoopStatus>(aps.LoopJson)?.Cob?.Timestamp) ?? statusMills)
                : null;

        var suggested = Read<OpenApsSuggested>(aps.SuggestedJson);
        var enacted = Read<OpenApsSuggested>(aps.EnactedJson);
        if (suggested is null && enacted is null)
            return aps.Cob is { } stored ? (stored, statusMills) : null;

        (double Cob, long Mills)? Of(OpenApsSuggested? command) =>
            command?.COB is { } cob ? (cob, ToMills(command.Timestamp) ?? statusMills) : null;

        return (Of(enacted), Of(suggested)) switch
        {
            ({ } e, { } s) => e.Mills > s.Mills ? e : s,
            ({ } e, null) => e,
            (null, { } s) => s,
            _ => null,
        };
    }

    /// <summary>
    /// Loop's <c>iob.timestamp</c>, or the <c>iob.time</c> of an OpenAPS status, else its <c>iob.timestamp</c>,
    /// as Nightscout reads them; null when the snapshot stores neither as a time.
    /// </summary>
    public static long? IobMills(ApsSnapshot aps) =>
        ToMills(aps.AidAlgorithm == AidAlgorithm.Loop
            ? Read<LoopStatus>(aps.LoopJson)?.Iob?.Timestamp
            : OpenApsIobTime(aps));

    /// <summary>
    /// The <c>activity</c> an OpenAPS status reported in its <c>iob</c>, as the device sent it; null for
    /// Loop, which reports none, and when the status sent none or one that is not a number.
    /// </summary>
    public static double? IobActivity(ApsSnapshot aps) =>
        aps.AidAlgorithm != AidAlgorithm.Loop
        && OpenApsIob(aps) is { } iob
        && iob.TryGetProperty(ActivityName, out var activity)
        && activity.ValueKind == JsonValueKind.Number
            ? activity.GetDouble()
            : null;

    private static string? OpenApsIobTime(ApsSnapshot aps) =>
        OpenApsIob(aps) is { } iob
            ? StringOf(iob, TimeName) is { Length: > 0 } time ? time : StringOf(iob, TimestampName)
            : null;

    private static JsonElement? OpenApsIob(ApsSnapshot aps)
    {
        if (aps.AdditionalProperties is null
            || !aps.AdditionalProperties.TryGetValue(OpenApsExtrasKey, out var stored)
            || stored is null
            || JsonSerializer.SerializeToElement(stored) is not { ValueKind: JsonValueKind.Object } openAps
            || !openAps.TryGetProperty(IobName, out var iob)
            || iob.ValueKind != JsonValueKind.Object)
            return null;

        return iob;
    }

    private static string? StringOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? ToMills(string? timestamp) =>
        UploaderTimestamp.ParseUtcDateTime(timestamp)?.ToMills();

    /// <summary>A column or blob a client sent may be any text, so text that does not parse reads as absent.</summary>
    public static T? Read<T>(string? json) where T : class
    {
        if (string.IsNullOrEmpty(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
