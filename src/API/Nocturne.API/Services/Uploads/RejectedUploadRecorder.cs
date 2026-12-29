using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Configuration;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Uploads;

/// <inheritdoc cref="IRejectedUploadRecorder"/>
/// <remarks>
/// <para>
/// A treatment is the same rejected upload when it carries the same client id, or, without one, the
/// same payload, so a resend (a v1 uploader's, a v3 client retrying a 400, a connector re-reading a
/// page) counts an occurrence instead of adding a row. Of every other record only the cause is kept
/// (<see cref="RefusedUpload"/>), and one row counts the records it refused.
/// </para>
/// <para>
/// The payload is kept bounded: string values longer than <see cref="MaxStringLength"/> are cut,
/// and a payload still longer than <see cref="MaxPayloadLength"/> is kept as an excerpt. Unpaired
/// surrogates and NUL, which PostgreSQL's jsonb refuses and which are what a 22021 or 22P05 refusal
/// is about, are replaced with U+FFFD first, so the refusal can be kept at all.
/// </para>
/// <para>
/// The owner is told once per new rejected upload, not per occurrence: each new one replaces the
/// last notification, and a resend of one already kept tells them nothing again. Its title and
/// subtitle are keys the frontend's <c>notification-labels.svelte.ts</c> resolves.
/// </para>
/// </remarks>
public sealed class RejectedUploadRecorder(
    IRejectedUploadStore store,
    IInAppNotificationService notifications,
    ITenantOwnerResolver owners,
    ITenantAccessor tenant,
    TimeProvider clock,
    ILogger<RejectedUploadRecorder> logger) : IRejectedUploadRecorder
{
    internal const int MaxStringLength = 1024;

    internal const int MaxPayloadLength = 32 * 1024;

    private const string NotificationSource = "rejected-uploads";

    private static readonly JsonSerializerOptions PayloadOptions = NightscoutJsonOptions.Create();

    public Task RecordTreatmentsAsync(
        IReadOnlyList<BulkWriteRejection<Treatment>> refused, CancellationToken ct = default)
    {
        var seenAt = clock.GetUtcNow().UtcDateTime;
        return KeepAsync(refused.Select(rejection => ToUpload(rejection, seenAt)));
    }

    public Task RecordAsync(IReadOnlyList<RefusedUpload> refused, CancellationToken ct = default)
    {
        var seenAt = clock.GetUtcNow().UtcDateTime;
        return KeepAsync(refused.GroupBy(cause => cause).Select(cause => ToUpload(cause.Key, cause.Count(), seenAt)));
    }

    private async Task KeepAsync(IEnumerable<RejectedUpload> uploads)
    {
        var anyNew = false;

        foreach (var upload in uploads)
        {
            try
            {
                anyNew |= await store.UpsertAsync(upload, CancellationToken.None);
            }
            catch (Exception ex) when (StoreFailure.Is(ex)) { LogUnrecorded(ex); }
        }

        if (anyNew)
            await NotifyOwnerAsync();
    }

    public async Task<int> ClearAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        var cleared = await store.DeleteAsync(ids, ct);
        var left = (await store.GetAsync(1, 0, ct)).Pagination.Total;
        if (left == 0 && await owners.GetOwnerSubjectIdAsync(tenant.TenantId, ct) is { } owner)
            await notifications.ArchiveBySourceAsync(
                owner, InAppNotificationType.DataRejectedUploads, NotificationSource, NotificationArchiveReason.Completed, ct);
        return cleared;
    }

    internal static RejectedUpload ToUpload(BulkWriteRejection<Treatment> rejection, DateTime seenAt)
    {
        var (payload, bytes) = BoundedPayload(rejection.Record);
        return new RejectedUpload
        {
            RecordType = "treatment",
            Identity = Hash(
                rejection.Record.Id is not { Length: > 0 } id ? "payload:" + payload
                : rejection.Change is { } change ? $"id:{id};change:{change}"
                : "id:" + id),
            Payload = payload,
            PayloadBytes = bytes,
            Reason = rejection.Reason,
            Origin = Clean(rejection.Record.DataSource) ?? "api",
            App = Clean(rejection.Record.EnteredBy),
            Device = Clean(DeviceOf(rejection.Record)),
            LastSeenAt = seenAt,
        };
    }

    private static RejectedUpload ToUpload(RefusedUpload refused, int occurrences, DateTime seenAt)
    {
        const string noPayload = "{}";
        return new RejectedUpload
        {
            RecordType = refused.RecordType,
            Identity = Hash(JsonSerializer.Serialize(
                new[] { refused.Reason, refused.Origin, refused.App, refused.Device, refused.Document }.Select(Clean))),
            Payload = noPayload,
            PayloadBytes = noPayload.Length,
            Reason = refused.Reason,
            Origin = Clean(refused.Origin) is { Length: > 0 } origin ? origin : "api",
            App = Clean(refused.App),
            Device = Clean(refused.Device),
            Occurrences = occurrences,
            LastSeenAt = seenAt,
        };
    }

    /// <returns>The payload to keep, and the size in bytes of the record before it was bounded.</returns>
    internal static (string Payload, int Bytes) BoundedPayload(Treatment treatment)
    {
        var received = treatment.AdditionalProperties;
        JsonNode? node;
        try
        {
            treatment.AdditionalProperties = received is null ? null : WithStorableNames(received);
            node = WithDosesAsSent(Storable(JsonSerializer.SerializeToElement(treatment, PayloadOptions)), treatment.UnreadDosesAsSent);
        }
        finally
        {
            treatment.AdditionalProperties = received;
        }

        // A body that could not be read was refused before its credentials were removed.
        if (node is JsonObject document)
        {
            foreach (var name in UploadedCredentials.Names)
                document.Remove(name);
        }

        var whole = node?.ToJsonString() ?? "null";
        var bytes = Encoding.UTF8.GetByteCount(whole);

        var bounded = (Shortened(node)?.ToJsonString() ?? "null");
        if (bounded.Length > MaxPayloadLength)
            bounded = new JsonObject { ["excerpt"] = ColumnText.Fit(bounded, MaxPayloadLength) }.ToJsonString();

        return (bounded, bytes);
    }

    /// <summary>
    /// <paramref name="payload"/> with the fields <paramref name="sent"/> holds in place of what was read of them. They come
    /// first, so an excerpt holds them.
    /// </summary>
    private static JsonNode? WithDosesAsSent(JsonNode? payload, IReadOnlyDictionary<string, JsonElement>? sent)
    {
        if (sent is null || payload is not JsonObject read)
            return payload;

        var shown = new JsonObject();
        foreach (var (name, value) in sent)
            shown[Clean(name)!] = Storable(value);
        foreach (var (name, value) in read.Where(field => !sent.Keys.Contains(field.Key, StringComparer.OrdinalIgnoreCase)))
            shown[name] = value?.DeepClone();
        return shown;
    }

    /// <summary>The extension data as the serializer can write it: it refuses the escape of an unpaired surrogate.</summary>
    private static Dictionary<string, object> WithStorableNames(Dictionary<string, object> received)
    {
        var storable = new Dictionary<string, object>();
        foreach (var (name, value) in received)
            storable[Clean(name)!] = value is JsonElement element ? Repaired(element) : value;
        return storable;
    }

    private static JsonElement Repaired(JsonElement value) =>
        JsonElement.Parse(StorableText.RepairJsonEscapes(value.GetRawText()));

    /// <summary>
    /// <paramref name="value"/> as jsonb can hold it. As in jsonb, the last of two fields with one name counts. A number
    /// that jsonb refuses, or would write out in thousands of digits, is kept as text.
    /// </summary>
    private static JsonNode? Storable(JsonElement value) => StorableNode(Repaired(value));

    private static JsonNode? StorableNode(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new JsonObject();
                foreach (var property in value.EnumerateObject())
                    obj[Clean(property.Name)!] = StorableNode(property.Value);
                return obj;
            case JsonValueKind.Array:
                return new JsonArray([.. value.EnumerateArray().Select(StorableNode)]);
            case JsonValueKind.String:
                return JsonValue.Create(Clean(value.GetString()));
            case JsonValueKind.Number when !IsStorableNumber(value):
                return JsonValue.Create(value.GetRawText());
            case JsonValueKind.Null:
                return null;
            default:
                return JsonValue.Create(value);
        }
    }

    private static bool IsStorableNumber(JsonElement value)
    {
        const int maxDigits = 64;
        var raw = value.GetRawText();
        return raw.Length <= maxDigits && value.TryGetDecimal(out var number)
            && (number != 0 || !raw.Contains('e', StringComparison.OrdinalIgnoreCase));
    }

    private static JsonNode? Shortened(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Shortened(p.Value?.DeepClone())))),
        JsonArray array => new JsonArray([.. array.Select(e => Shortened(e?.DeepClone()))]),
        JsonValue value when value.TryGetValue<string>(out var text) && text.Length > MaxStringLength =>
            JsonValue.Create(ColumnText.Cut(text, MaxStringLength, "…")),
        _ => node?.DeepClone(),
    };

    /// <summary>Replaces unpaired surrogates and NUL, which jsonb refuses, with U+FFFD.</summary>
    internal static string? Clean(string? text) => text is null ? null : StorableText.ForJsonb(text);

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Clean(value)!)));

    private static string? DeviceOf(Treatment treatment) =>
        treatment.AdditionalProperties?.TryGetValue("device", out var device) == true ? device?.ToString() : null;

    private void LogUnrecorded(Exception ex) =>
        logger.LogError(ex, "Could not keep a refused record in the rejected uploads");

    private async Task NotifyOwnerAsync()
    {
        try
        {
            if (await owners.GetOwnerSubjectIdAsync(tenant.TenantId, CancellationToken.None) is not { } owner)
                return;

            await notifications.ArchiveBySourceAsync(
                owner, InAppNotificationType.DataRejectedUploads, NotificationSource, NotificationArchiveReason.Superseded, CancellationToken.None);
            await notifications.CreateNotificationAsync(
                userId: owner,
                type: InAppNotificationType.DataRejectedUploads,
                title: NotificationLabel.RejectedUploads.ToWireString(),
                category: NotificationCategory.Informational,
                source: NotificationSource,
                subtitle: NotificationLabel.RejectedUploadsSubtitle.ToWireString(),
                sourceId: NotificationSource,
                actions: [new NotificationActionDto { ActionId = NotificationActionId.Review.ToWireString(), Label = NotificationLabel.Review.ToWireString(), Icon = "eye", Variant = "default" }],
                cancellationToken: CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex)) { LogUnnotified(ex); }
    }

    private void LogUnnotified(Exception ex) =>
        logger.LogError(ex, "Could not tell the owner about rejected uploads");
}
