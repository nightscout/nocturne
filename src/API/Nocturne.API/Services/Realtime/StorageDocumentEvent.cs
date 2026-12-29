using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// The storage <c>create</c> or <c>update</c> event for one record of a Nightscout collection, as
/// <see cref="ISignalRBroadcastService.BroadcastStorageCreateAsync"/> and
/// <see cref="ISignalRBroadcastService.BroadcastStorageUpdateAsync"/> send it. See
/// <see cref="StorageDeleteEvent"/> for why <c>colName</c> is spelled out.
/// </summary>
/// <remarks>
/// Nightscout broadcasts the stored document, which holds only the keys its uploader sent. A model
/// property the upload left unset therefore has to stay off the wire rather than arrive as
/// <c>null</c>: AAPS reads devicestatus with Gson, which throws on a <c>null</c> where its model
/// declares an object, so an upload carrying <c>"openaps": {}</c> echoed back as
/// <c>"openaps": {"suggested": null, …}</c> crashes the uploader that sent it.
/// A record dated past the clock-skew bound is flagged <see cref="BeyondClockSkew"/>: the bridge
/// leaves the event out of its category rooms, strips the field, and sends classic deltas and v3
/// clients the event as Nightscout does. The field name is <c>BEYOND_CLOCK_SKEW_FIELD</c> in the bridge's
/// <c>legacy-delta.ts</c>.
/// </remarks>
/// <param name="ColName">The collection the record belongs to.</param>
/// <param name="Doc">The record.</param>
internal sealed record StorageDocumentEvent(
    [property: JsonPropertyName("colName")] string ColName,
    [property: JsonPropertyName("doc")] object Doc
)
{
    /// <summary>The record is dated past <see cref="DeviceClockSkew.LatestCredible"/>. Absent from the wire when false.</summary>
    [JsonPropertyName("beyondClockSkew")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BeyondClockSkew { get; init; }

    /// <summary>
    /// The bridge does not send the event to v3 <c>/storage</c> clients (<see cref="Treatment.WithheldFromLoops"/>), and
    /// strips the field, <c>WITHHELD_FROM_V3_FIELD</c> in its <c>legacy-delta.ts</c>. Absent from the wire when false.
    /// </summary>
    [JsonPropertyName("withheldFromV3")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WithheldFromV3 { get; init; }

    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> OmittingNulls = [];

    /// <summary>
    /// The event with its document serialized as the hub sends payloads, less every <c>null</c>
    /// property and every food amount nobody sent (<see cref="FoodAmounts.OmitUnstated"/>), and with the Loop
    /// target ranges as arrays (<see cref="LoopTargetRangeArrayConverter.ServeAsArrays"/>). A property that declares its own
    /// <see cref="JsonIgnoreCondition"/> keeps it.
    /// </summary>
    /// <param name="payloadOptions">
    /// <see cref="Microsoft.AspNetCore.SignalR.JsonHubProtocolOptions.PayloadSerializerOptions"/>.
    /// </param>
    internal StorageDocumentEvent OnWire(JsonSerializerOptions payloadOptions)
    {
        var options = OmittingNulls.GetValue(
            payloadOptions,
            static payload => new JsonSerializerOptions(payload)
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                TypeInfoResolver = (payload.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver())
                    .WithAddedModifier(LoopTargetRangeArrayConverter.ServeAsArrays)
                    .WithAddedModifier(FoodAmounts.OmitUnstated),
            }
        );

        return this with { Doc = JsonSerializer.SerializeToElement(Doc, Doc.GetType(), options) };
    }
}
