using Nocturne.API.Models;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.API.Services.Connectors;

/// <summary>What the tenant's connectors could not read, as a person sees it.</summary>
public interface IConnectorUnreadRecords
{
    /// <summary>The note of each connector that has one, by the canonical name of the connector.</summary>
    Task<IReadOnlyDictionary<string, ConnectorUnreadRecordsDto>> GetNotesAsync(CancellationToken ct = default);

    /// <summary>
    /// Ends the note of <paramref name="connectorName"/> for everyone, for the records first left out no later than
    /// <paramref name="through"/>, and the owners' notifications with it.
    /// </summary>
    Task DismissAsync(string connectorName, DateTime through, CancellationToken ct = default);

    /// <summary>
    /// Brings the owners' notifications in line with what <paramref name="connectorName"/> still has to read, which is
    /// nothing once its configuration is deleted.
    /// </summary>
    Task UpdateNotificationsAsync(string connectorName, CancellationToken ct = default);
}

/// <inheritdoc cref="IConnectorUnreadRecords"/>
/// <remarks>
/// <para>
/// Every record stands on the connector until a sync reads it or a person dismisses it. Every owner also gets a
/// notification, one for the doses and one for the basal program of a connector, when insulin on board or the basal rate
/// is wrong now: for a dose of the last <see cref="DoseNoticeAge"/>, and for the program the pump runs whatever its age.
/// </para>
/// <para>
/// An owner has at most one of each at a time. The first record creates it and later ones only raise its number. An
/// owner who dismissed it gets another only for a record that no owner was told of
/// (<see cref="StandingUnreadRecord.AnnouncedAt"/>), and so does a person who becomes an owner later.
/// </para>
/// <para>
/// The records and the notifications are not written together, so every run brings the notifications in line again
/// (<see cref="UpdateNotificationsAsync"/>). That repairs one a failure or a dismissal during a run left behind.
/// </para>
/// </remarks>
public sealed class ConnectorUnreadRecords(
    IUnreadRecordRepository records,
    IInAppNotificationService notifications,
    ITenantOwnerResolver owners,
    ITenantAccessor tenant,
    TimeProvider time,
    ILogger<ConnectorUnreadRecords> logger) : IUnreadRecordKeeper, IConnectorUnreadRecords
{
    internal static readonly TimeSpan DoseNoticeAge = TimeSpan.FromHours(24);

    private const InAppNotificationType NoticeType = InAppNotificationType.ConnectorInsulinUnread;

    /// <summary>What a notification is about.</summary>
    private sealed record Topic(string Key, UnreadRecordKind Kind, NotificationLabel Title, NotificationLabel Subtitle);

    private static readonly Topic[] Topics =
    [
        new("doses", UnreadRecordKind.Insulin, NotificationLabel.DosesUnread, NotificationLabel.DosesUnreadSubtitle),
        new("basal-program", UnreadRecordKind.BasalProgram,
            NotificationLabel.BasalProgramUnread, NotificationLabel.BasalProgramUnreadSubtitle),
    ];

    public async Task<IReadOnlyDictionary<string, UnreadRecordKind>> StandingAsync(
        string source, CancellationToken cancellationToken = default) =>
        ConnectorOf(source) is { } connector
            ? (await records.GetAsync(connector, cancellationToken)).ToDictionary(r => r.Record.Key, r => r.Record.Kind, StringComparer.Ordinal)
            : new Dictionary<string, UnreadRecordKind>();

    public async Task KeepAsync(
        string source, IReadOnlyCollection<UnreadRecord> leftOut, IReadOnlyCollection<string> read,
        CancellationToken cancellationToken = default)
    {
        if (ConnectorOf(source) is not { } connector)
            return;

        if ((leftOut.Count > 0 || read.Count > 0) && !await records.ApplyAsync(connector, leftOut, read, cancellationToken))
        {
            logger.LogWarning("No connector configuration found for {Source}; what it could not read is not kept", source);
            return;
        }

        try
        {
            await UpdateNotificationsAsync(connector, cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            logger.LogError(ex, "Could not bring the notifications on what {Source} could not read in line; the next sync tries again", source);
        }
    }

    public async Task<IReadOnlyDictionary<string, ConnectorUnreadRecordsDto>> GetNotesAsync(CancellationToken ct = default) =>
        (await records.GetShownAsync(ct))
            .GroupBy(r => r.ConnectorName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(connector => connector.Key, NoteOf, StringComparer.OrdinalIgnoreCase);

    public async Task DismissAsync(string connectorName, DateTime through, CancellationToken ct = default)
    {
        await records.DismissAsync(connectorName, through, ct);
        await UpdateNotificationsAsync(connectorName, ct);
    }

    private static ConnectorUnreadRecordsDto NoteOf(IEnumerable<StandingUnreadRecord> connector)
    {
        var shown = connector.ToList();
        var doses = shown.Where(r => r.Record.Kind is UnreadRecordKind.Carbs or UnreadRecordKind.Insulin).ToList();
        return new ConnectorUnreadRecordsDto
        {
            Records = shown.Count(r => r.Record.Kind is UnreadRecordKind.Record),
            Doses = doses.Count,
            NewestDoseAt = doses.Max(r => r.Record.At),
            BasalPrograms =
            [
                .. shown.Where(r => r.Record.Kind is UnreadRecordKind.BasalProgram)
                    .Select(r => new UnreadableBasalProgram(r.Record.Name ?? "", r.Record.KeepsEarlierVersion, r.Record.IsActive)),
            ],
            Through = shown.Max(r => r.FirstLeftOutAt),
        };
    }

    public async Task UpdateNotificationsAsync(string connectorName, CancellationToken ct = default)
    {
        var connector = ConnectorNames.Canonical(connectorName);
        var shown = (await records.GetAsync(connector, ct)).Where(r => r.DismissedAt is null).ToList();
        var ownerIds = await owners.GetOwnerSubjectIdsAsync(tenant.TenantId, ct);
        if (ownerIds.Count == 0)
            return;

        foreach (var topic in Topics)
        {
            var sourceId = $"{connector}:{topic.Key}";
            var about = shown.Where(r => r.Record.Kind == topic.Kind && (r.AnnouncedAt is not null || CountsNow(r.Record))).ToList();
            if (about.Count == 0)
            {
                foreach (var owner in ownerIds)
                    await notifications.ArchiveBySourceAsync(owner, NoticeType, sourceId, NotificationArchiveReason.ConditionMet, ct);
                continue;
            }

            var isNew = about.Any(r => r.AnnouncedAt is null);
            var metadata = MetadataOf(connector, about);
            foreach (var owner in ownerIds)
            {
                if (isNew && await notifications.CreateNotificationUnlessActiveAsync(
                        owner, NoticeType, topic.Title.ToWireString(), sourceId,
                        subtitle: topic.Subtitle.ToWireString(), metadata: metadata, cancellationToken: ct))
                    continue;

                await notifications.ReplaceMetadataBySourceAsync(owner, NoticeType, sourceId, metadata, cancellationToken: ct);
            }

            await records.MarkAnnouncedAsync([.. about.Where(r => r.AnnouncedAt is null).Select(r => r.Id)], ct);
        }
    }

    /// <summary>Whether insulin on board or the basal rate is wrong now without <paramref name="record"/>.</summary>
    private bool CountsNow(UnreadRecord record) => record.Kind switch
    {
        UnreadRecordKind.Insulin => record.At >= time.GetUtcNow().UtcDateTime - DoseNoticeAge,
        UnreadRecordKind.BasalProgram => record.IsActive,
        _ => false,
    };

    private static Dictionary<string, object> MetadataOf(string connector, List<StandingUnreadRecord> about)
    {
        var metadata = new Dictionary<string, object>
        {
            [NotificationParameters.ConnectorName] =
                ConnectorMetadataService.GetRegistrationByConnectorId(connector)?.DisplayName ?? connector,
            [NotificationParameters.UnreadCount] = about.Count,
        };
        if (about.MaxBy(r => r.FirstLeftOutAt)!.Record is { Kind: UnreadRecordKind.BasalProgram } program)
        {
            metadata[NotificationParameters.BasalProgramName] = program.Name ?? "";
            metadata[NotificationParameters.KeepsEarlierVersion] = program.KeepsEarlierVersion;
        }

        return metadata;
    }

    private static string? ConnectorOf(string source) =>
        ConnectorMetadataService.GetByDataSourceId(source) is { } connector
            ? ConnectorNames.Canonical(connector.ConnectorName)
            : null;
}
