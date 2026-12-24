using System.Text.Json;
using System.Text.Json.Nodes;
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

    /// <summary>The keys Trio sends a command's target under when it sends no <c>targetBG</c>, in the order they are read.</summary>
    public const string CurrentTargetName = "current_target";

    /// <inheritdoc cref="CurrentTargetName"/>
    public const string TargetBgName = "target_bg";

    /// <summary>
    /// A command's target below this is in mmol/L. Trio converts <c>current_target</c>, but not <c>bg</c> or
    /// <c>eventualBG</c>, when the app is set to mmol/L, and names no unit, so only the value tells: no target is this
    /// low in mg/dL or this high in mmol/L.
    /// </summary>
    public const double MmolTargetCeiling = 30;

    /// <summary>
    /// The glucose target of <paramref name="command"/> in mg/dL: the first of <c>targetBG</c>,
    /// <see cref="CurrentTargetName"/> and <see cref="TargetBgName"/> that is a positive number. Null when none is.
    /// </summary>
    public static double? TargetMgdl(OpenApsSuggested? command)
    {
        double?[] sent = [command?.TargetBG, Extra(CurrentTargetName), Extra(TargetBgName)];
        return sent.FirstOrDefault(target => target > 0) is { } found
            ? GlucoseUnits.ToMgdl(found, found < MmolTargetCeiling ? GlucoseUnit.Mmol : GlucoseUnit.MgDl)
            : null;

        double? Extra(string name) =>
            command?.ExtensionData?.GetValueOrDefault(name) is { ValueKind: JsonValueKind.Number } number
                ? ParseNumber(number.GetRawText())
                : null;
    }

    /// <summary>The slim projection of <paramref name="aps"/> the series reads carry (<see cref="ApsIobCobPoint"/>).</summary>
    public static ApsIobCobPoint IobCobPoint(ApsSnapshot aps)
    {
        var (enactedCob, enactedTimestamp) = CommandFacts(aps.EnactedJson);
        var (suggestedCob, suggestedTimestamp) = CommandFacts(aps.SuggestedJson);
        var openApsIob = OpenApsIob(aps);
        return new ApsIobCobPoint(
            aps.Timestamp, aps.Iob, aps.Cob, aps.ClosedLoop,
            new ApsCobFacts(
                aps.AidAlgorithm,
                aps.LegacyId is not null,
                aps.AidAlgorithm == AidAlgorithm.Loop ? LoopCobTimestamp(aps.LoopJson) : null,
                enactedCob, enactedTimestamp,
                suggestedCob, suggestedTimestamp),
            IobMills(
                aps.AidAlgorithm,
                LoopIobTimestamp(aps.LoopJson),
                ScalarOf(openApsIob, TimeName, JsonValueKind.String),
                ScalarOf(openApsIob, TimestampName, JsonValueKind.String)),
            aps.BolusIob,
            aps.BasalIob,
            IobActivity(aps.AidAlgorithm, ScalarOf(openApsIob, ActivityName, JsonValueKind.Number)),
            aps.Device,
            aps.CorrelationId);
    }

    /// <summary>
    /// A command's <c>COB</c>, when it is a JSON number, and its <c>timestamp</c> as text. Read from the
    /// document, not the typed command, so that a field of another type cannot cost the command its COB:
    /// <c>ApsSnapshotRepository.GetIobCobPointsAsync</c> reads the same scalars in SQL and the two
    /// must agree.
    /// </summary>
    private static (double? Cob, string? Timestamp) CommandFacts(string? json)
    {
        if (ParseObject(json) is not { } command)
            return (null, null);

        using (command)
        {
            var root = command.RootElement;
            return (
                root.TryGetProperty("COB", out var cob) && cob.ValueKind == JsonValueKind.Number ? ParseNumber(cob.GetRawText()) : null,
                root.TryGetProperty(TimestampName, out var timestamp) ? TextOf(timestamp) : null);
        }
    }

    /// <summary>
    /// A JSON number from its text, read the same way for a snapshot and for the text the series SQL
    /// returns. A value outside the double range, which jsonb stores, is no number; one that underflows
    /// to zero is zero.
    /// </summary>
    public static double? ParseNumber(string? text) =>
        SourceNumber.TryParseInvariant(text, out var number) ? number : null;

    private static string? LoopIobTimestamp(string? json)
    {
        if (ParseObject(json) is not { } loop)
            return null;

        using (loop)
        {
            return loop.RootElement.TryGetProperty(IobName, out var iob) && iob.ValueKind == JsonValueKind.Object
                ? ScalarOf(iob, TimestampName, JsonValueKind.String)
                : null;
        }
    }

    private static string? LoopCobTimestamp(string? json)
    {
        if (ParseObject(json) is not { } loop)
            return null;

        using (loop)
        {
            return loop.RootElement.TryGetProperty("cob", out var cob) && cob.ValueKind == JsonValueKind.Object
                && cob.TryGetProperty(TimestampName, out var timestamp)
                    ? TextOf(timestamp)
                    : null;
        }
    }

    /// <summary>
    /// How the cycle of a stored Loop status failed (<see cref="DeviceStatusJson.LoopFailure"/>), and Loop's own
    /// words for it when it gave any. Null when it did not fail.
    /// </summary>
    public static (LoopFailureKind Kind, string? Reason)? LoopFailure(string? loopJson)
    {
        if (ParseNode(loopJson) is not { } loop || DeviceStatusJson.LoopFailure(loop) is not { } kind)
            return null;

        var reason = kind == LoopFailureKind.Reported ? loop["failureReason"]!.ToString() : null;
        return (kind, string.IsNullOrWhiteSpace(reason) ? null : reason);
    }

    /// <summary>
    /// When the command <paramref name="aps"/> reports as enacted was enacted. Uploaders send the last enacted
    /// command again with every status (<see cref="FreshestCommand"/>), so it is the command's own time, as the v2
    /// properties read it. The status dates a command that gives no time, one that cannot be read, or one after
    /// <paramref name="latestCredible"/> (<see cref="DeviceClockSkew.LatestCredible"/>).
    /// </summary>
    public static long EnactedMills(ApsSnapshot aps, DateTime latestCredible)
    {
        var own = aps.AidAlgorithm == AidAlgorithm.Loop
            ? ParseNode(aps.LoopJson)?["enacted"] is JsonObject loopCommand ? DeviceStatusJson.LoopEnactedMoment(loopCommand) : null
            : ParseNode(aps.EnactedJson) is { } command ? DeviceStatusJson.OpenApsEnactedMoment(command) : null;
        return own is { } mills && mills <= latestCredible.ToMills() ? mills : aps.Mills;
    }

    private static JsonObject? ParseNode(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonDocument? ParseObject(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;

        try
        {
            var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return document;

            document.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The text PostgreSQL's <c>-&gt;&gt;</c> returns for a jsonb value: a string as itself, JSON null as
    /// none, a number in its normalised form, a boolean as <c>true</c> or <c>false</c>. An object or array
    /// keeps its raw text, which does not parse as a time on either side.
    /// </summary>
    private static string? TextOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        JsonValueKind.Number when decimal.TryParse(
            value.GetRawText(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var number)
                => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => value.GetRawText(),
    };

    /// <summary>
    /// The COB a snapshot reports and when its device computed it, as Nightscout reads a device
    /// status: Loop's <c>cob</c>, or the COB of the newer stored OpenAPS command that carries one,
    /// <c>suggested</c> winning a tie. A command without a timestamp is dated by the status, as
    /// Nightscout 15.0.9 dates it, under the one rule <c>DeviceReportedValues</c> states for IOB and COB.
    /// Null where there is no COB to report.
    /// </summary>
    /// <param name="stored">The snapshot's <see cref="ApsSnapshot.Cob"/> column.</param>
    /// <param name="statusMills">When the status was uploaded.</param>
    /// <param name="facts">What the snapshot stores beside the column.</param>
    /// <remarks>
    /// Where no stored command carries a COB, the column stands, dated by the status: a native v4 upload
    /// sets the column and the command blobs independently. A decomposed v1 device status stores its
    /// top-level <c>openaps.cob</c>, which Nightscout does not read, in the column, so without a
    /// command COB it reports none.
    /// </remarks>
    public static (double Cob, long Mills)? DeviceCob(double? stored, long statusMills, ApsCobFacts facts)
    {
        if (facts.Algorithm == AidAlgorithm.Loop)
            return stored is { } loopCob ? (loopCob, ToMills(facts.LoopCobTimestamp) ?? statusMills) : null;

        (double Cob, long Mills)? Of(double? cob, string? timestamp) =>
            cob is { } value ? (value, ToMills(timestamp) ?? statusMills) : null;

        var enacted = Of(facts.EnactedCob, facts.EnactedTimestamp);
        var suggested = Of(facts.SuggestedCob, facts.SuggestedTimestamp);
        return (enacted, suggested) switch
        {
            ({ } e, { } s) => e.Mills > s.Mills ? e : s,
            ({ } e, null) => e,
            (null, { } s) => s,
            _ when !facts.FromDeviceStatus && stored is { } column => (column, statusMills),
            _ => null,
        };
    }

    /// <summary>
    /// When the device computed its IOB, as Nightscout reads it: Loop's <c>iob.timestamp</c>, or the
    /// <c>iob.time</c> of an OpenAPS status, else its <c>iob.timestamp</c>. Null when neither is a time.
    /// Each argument is a JSON string's text, as a snapshot stores it and as the series SQL returns it.
    /// </summary>
    public static long? IobMills(
        AidAlgorithm algorithm, string? loopIobTimestamp, string? openApsIobTime, string? openApsIobTimestamp) =>
        ToMills(algorithm == AidAlgorithm.Loop
            ? loopIobTimestamp
            : openApsIobTime is { Length: > 0 } time ? time : openApsIobTimestamp);

    /// <summary>
    /// The <c>activity</c> an OpenAPS status reported in its <c>iob</c>, from the text of its JSON number;
    /// null for Loop, which reports none, and when the status sent none.
    /// </summary>
    public static double? IobActivity(AidAlgorithm algorithm, string? openApsIobActivity) =>
        algorithm == AidAlgorithm.Loop ? null : ParseNumber(openApsIobActivity);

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

    /// <summary>
    /// <paramref name="name"/> in <paramref name="element"/> when it is a JSON value of <paramref name="kind"/>:
    /// a string as itself, a number as its raw text.
    /// </summary>
    private static string? ScalarOf(JsonElement? element, string name, JsonValueKind kind) =>
        element is { } found && found.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? kind == JsonValueKind.String ? value.GetString() : value.GetRawText()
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
