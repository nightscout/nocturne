using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Writes entry data back to the upstream Nightscout instance.
/// </summary>
/// <remarks>
/// Nightscout has no update of an entry. A POST replaces the one entry of the same <c>sysTime</c> and
/// <c>type</c>, and inserts where there is none. So an edit is POSTed with the <c>sysTime</c> of the copy
/// upstream holds. An edit that moved the time or changed the type is inserted beside that copy, which is
/// then deleted by its own <c>_id</c>: in that order, so a failure between the two leaves both and never
/// neither, and the next edit deletes the one left behind. An edit carries no <c>_id</c>, which up to
/// 15.0.6 Nightscout refuses to change and stores as a string where it inserts; its <c>identifier</c>
/// names the record. A reading whose type was changed is stored, and announced, as a new one, so a created
/// entry is sent as an edit when a reading of another type holds its id. An edit moved onto the time and
/// type of another entry replaces that one, since Nightscout holds no two.
/// </remarks>
public class NightscoutEntryWriteBackSink(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    IDecomposedEntryKeys keys,
    ILogger<NightscoutEntryWriteBackSink> logger)
    : NightscoutRecordedWriteBackSink<Entry>(httpClient, configLoader, circuitBreaker, tenant, keys, logger)
{
    protected override JsonSerializerOptions SerializerOptions => UpstreamIdentityJson.Options;

    protected override string Endpoint => "/api/v1/entries";

    protected override string AnyTimeQuery => "find[date][$gte]=0";

    public override async Task OnCreatedAsync(IReadOnlyList<Entry> items, CancellationToken ct = default)
    {
        if (NightscoutPull.IsUnderWay || items.Count == 0 || await ResolveIfReadyAsync(ct) is null)
            return;

        var retyped = await keys.GetRetypedAsync(items, ct);
        await OnCreatedAsync(items, item => item.Id is { } id && retyped.Contains(id), ct);
    }

    public override Task OnCreatedAsync(Entry item, CancellationToken ct = default) => OnCreatedAsync([item], ct);

    /// <remarks>An entry without a legacy id goes by its row's uuid, which a legacy id may look like too.</remarks>
    protected override IEnumerable<WriteBackSentRecord> SentRecords(Entry item)
    {
        string[] documents = [AsPulled(item)];
        yield return new WriteBackSentRecord(item.Id, null, documents);
        if (Guid.TryParse(item.Id, out var rowId))
            yield return new WriteBackSentRecord(null, rowId, documents);
    }

    /// <inheritdoc cref="NightscoutTreatmentWriteBackSink.AsPulled" />
    internal static string AsPulled(Entry document) =>
        WriteBackFingerprint.Of(JsonSerializer.Deserialize<Entry>(
            JsonSerializer.Serialize(document, UpstreamIdentityJson.Options), UpstreamIdentityJson.ReadOptions)!);

    protected override async Task<bool> SendEditAsync(
        NightscoutConnectorConfiguration config, Entry item, CancellationToken ct)
    {
        if (item.Id is not { Length: > 0 } id)
            return await SendAsync(config, HttpMethod.Post, new[] { item }, SerializerOptions, ct);

        if (await FindHeldAsync(config, id, copy => InPlace(copy, item), ct) is not { } held)
            return false;

        if (held.Count > 0)
            await ReplacesCopiesAsync(item, held.Select(Fingerprint), ct);
        var named = held.FirstOrDefault();
        var target = held.FirstOrDefault(copy => InPlace(copy, item));
        var payload = UpstreamIdentityJson.Payload(item, id: null, target is null ? id : target.Identifier);
        if (target is null && named is not null)
            KeepUploaderFields(payload, named);
        payload["dateString"] = At(
            target is null ? DateTimeOffset.FromUnixTimeMilliseconds(item.Mills) : Instant(target.SysTime)!.Value,
            item.UtcOffset ?? target?.UtcOffset);
        if (!await SendAsync(config, HttpMethod.Post, new[] { payload }, null, ct))
            return false;

        // A copy under the same _id in its other form is left: from 15.0.7 no delete tells the two apart.
        foreach (var old in held.Where(copy => copy.Id != target?.Id))
        {
            if (!await RemoveAsync(config, old, ct))
                StillHeld(item, Fingerprint(old));
        }

        return true;
    }

    private static string Fingerprint(UpstreamCopy copy) => WriteBackFingerprint.Of(copy.Read<Entry>());

    /// <summary>
    /// Gives an edit moved off <paramref name="copy"/> the fields only its uploader set, which Nocturne does not
    /// store: the copy is deleted, and its document is all that holds them. What the edit sends wins. No field
    /// <see cref="Entry"/> reads is taken from the copy, which leaves out every field Nightscout stamps on a stored
    /// entry and the values of each type.
    /// </summary>
    private static void KeepUploaderFields(JsonObject payload, UpstreamCopy copy)
    {
        foreach (var (name, value) in copy.Read<Entry>().AdditionalProperties ?? [])
            payload.TryAdd(name, JsonSerializer.SerializeToNode(value));
    }

    /// <summary>
    /// Whether a POST of <paramref name="item"/> dated by the <c>sysTime</c> of <paramref name="copy"/>
    /// replaces that copy. A copy the v3 API stored has no <c>sysTime</c>, and one spelled in any other
    /// form is not matched by the form Nightscout writes.
    /// </summary>
    private static bool InPlace(UpstreamCopy copy, Entry item) =>
        copy.Type == item.Type
        && copy.Date == item.Mills
        && Instant(copy.SysTime) is { } sysTime
        && IsoTimestamp.Format(sysTime) == copy.SysTime;

    private static DateTimeOffset? Instant(string? time) =>
        DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    /// <summary>The time with its offset, from which Nightscout takes the <c>sysTime</c> and the <c>utcOffset</c> it stores.</summary>
    private static string At(DateTimeOffset time, int? utcOffsetMinutes) =>
        time.ToOffset(TimeSpan.FromMinutes(utcOffsetMinutes ?? 0)).ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
}
