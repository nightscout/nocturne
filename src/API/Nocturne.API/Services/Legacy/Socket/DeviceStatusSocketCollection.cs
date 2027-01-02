using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Helpers;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>
/// The <c>devicestatus</c> collection. A new status re-sends the stored one with its
/// <c>NSCLIENT_ID</c>, or, when it has none, the one stored at its <c>created_at</c>, as upstream's
/// socket <c>dbAdd</c> matches it.
/// </summary>
/// <remarks>
/// Both are read from the statuses stored at the new one's <c>created_at</c>. Upstream finds an
/// <c>NSCLIENT_ID</c> anywhere in the collection; a re-send carries the document it sent, so its
/// time is the stored one's.
/// </remarks>
public sealed class DeviceStatusSocketCollection(IDeviceStatusService statuses, IDocumentProcessingService processing)
    : LegacySocketCollection<DeviceStatus>
{
    private const string NsClientIdField = "NSCLIENT_ID";

    public override string Name => "devicestatus";

    protected override DeviceStatus Prepare(DeviceStatus record)
    {
        processing.PurifyDocument(record);
        record.Device ??= string.Empty;
        return record;
    }

    protected override void PrepareChange(DeviceStatus record, IReadOnlyCollection<string> named, bool retimed)
    {
        processing.SanitizeNamed(record, named);
        record.Device ??= string.Empty;
        LegacyRetime.ToCreatedAt(record, named);
    }

    protected override void Retime(DeviceStatus record) => LegacyRetime.Release(record);

    protected override async Task<IReadOnlyList<DeviceStatus>> GetAsync(string id, CancellationToken cancellationToken) =>
        NoneOrOne(await statuses.GetDeviceStatusByIdAsync(id, cancellationToken));

    protected override async Task<IReadOnlyList<DeviceStatus>> GetUploadedAsync(
        DeviceStatus record, string id, CancellationToken cancellationToken)
    {
        await statuses.SettleServedIdsAsync([record], cancellationToken);
        return NoneOrOne(await statuses.GetDeviceStatusByUploadedIdAsync(record.Id ?? id, cancellationToken));
    }

    protected override async Task<IReadOnlyList<DeviceStatus>> CreateAsync(
        DeviceStatus record, CancellationToken cancellationToken) =>
        Stored(await statuses.CreateDeviceStatusesAsync([record], cancellationToken: cancellationToken));

    protected override Task<bool> UpdateAsync(string id, DeviceStatus record, CancellationToken cancellationToken) =>
        Accepted(statuses.ReplaceDeviceStatusAsync(id, record, cancellationToken));

    protected override Task DeleteAsync(string id, CancellationToken cancellationToken) =>
        statuses.DeleteDeviceStatusAsync(id, cancellationToken);

    protected override void SetId(DeviceStatus record, string id) => record.Id = id;

    protected override long? TimeOf(DeviceStatus record) => record.Mills;

    protected override async Task<bool> IsDeletedAsync(string id, CancellationToken cancellationToken) =>
        (await statuses.GetDeviceStatusTombstonesAsync(id, cancellationToken)).Count > 0;

    protected override async Task<IReadOnlyList<LegacySocketStored>?> DeduplicateAsync(
        DeviceStatus record, JsonObject document, CancellationToken cancellationToken)
    {
        if (!UploaderTimestamp.TryParse(record.CreatedAt, out var createdAt))
            return null;

        var at = Uri.EscapeDataString(IsoTimestamp.Format(createdAt.UtcDateTime));
        var stored = await statuses.GetDeviceStatusesAsync(
            FindQuery.ParseDeviceStatus($"find[created_at][$gte]={at}&find[created_at][$lte]={at}"),
            count: 1000, skip: 0, cancellationToken, descending: false);

        var nsClientId = NsClientIdOf(record);
        var match = stored.FirstOrDefault(candidate => nsClientId is null
            ? UploaderTimestamp.TryParse(candidate.CreatedAt, out var candidateAt) && candidateAt == createdAt
            : NsClientIdOf(candidate) == nsClientId);

        return match is null ? null : [Matched(match)];
    }

    private static string? NsClientIdOf(DeviceStatus status) =>
        status.ExtensionData?.GetValueOrDefault(NsClientIdField) is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } id
            ? KeptField.AnyKindAsText(id)
            : null;
}
