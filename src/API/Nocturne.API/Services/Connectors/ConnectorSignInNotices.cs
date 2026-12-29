using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Services.Notifications;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.API.Services.Connectors;

/// <summary>Tells the owners of a tenant that a connector gets no data until a person acts on its sign-in.</summary>
public interface IConnectorSignInNotices
{
    /// <summary>
    /// Sends each owner the notice for <paramref name="connector"/>, once until <see cref="EndAsync"/> or a
    /// person's write of the connector's settings. <paramref name="services"/> is a scope of the tenant. Settings
    /// that a person wrote since <paramref name="runStartedAt"/> can hold a new sign-in that the run did not use, so
    /// then the next run decides.
    /// </summary>
    Task SendAsync(
        IServiceProvider services, ConnectorNoticeName connector, DateTimeOffset runStartedAt, CancellationToken ct);

    /// <summary>
    /// Archives the notices of <paramref name="connector"/> for everyone who has them, for a connector that signed in,
    /// was turned off or has no configuration. When its sign-in ends within
    /// <see cref="ConnectorSignInNotices.ExpiryNotice"/>, at <paramref name="signInExpiresAt"/>, each owner is told of
    /// that once instead.
    /// </summary>
    Task EndAsync(
        IServiceProvider services, ConnectorNoticeName connector, CancellationToken ct, DateTime? signInExpiresAt = null);
}

/// <param name="Name">The connector's <c>ConnectorName</c>, which its configuration row carries.</param>
/// <param name="DisplayName">The brand name a person reads.</param>
public sealed record ConnectorNoticeName(string Name, string DisplayName);

/// <inheritdoc cref="IConnectorSignInNotices"/>
/// <remarks>
/// <para>
/// The connector's vendor state holds since when the person is needed
/// (<see cref="ConnectorVendorStateKeys.SignInNotice"/>). That time names the occurrence for
/// <see cref="OwnerNotices"/>, so an owner who dismissed the notice gets no second one while nothing changed, and
/// a person who becomes an owner later still gets one.
/// </para>
/// <para>
/// A person's write of the settings marks the occurrence as answered (<see cref="AnsweredAsync"/>). The notice
/// stands until the next run shows whether the answer worked, and a refusal after it is a new occurrence.
/// </para>
/// <para>A failure here is logged and never fails the sync: the next run tries again.</para>
/// </remarks>
public sealed class ConnectorSignInNotices(
    OwnerNotices notices,
    TimeProvider time,
    ILogger<ConnectorSignInNotices> logger) : IConnectorSignInNotices
{
    /// <summary>The <see cref="NotificationTemplate.Source"/> of the notice.</summary>
    public const string Source = "connector-sign-in";

    /// <summary>
    /// How far ahead of its end the owners are told of a sign-in that only a person can renew: long enough to come
    /// back from a holiday.
    /// </summary>
    public static readonly TimeSpan ExpiryNotice = TimeSpan.FromDays(14);

    /// <summary>
    /// Whether <paramref name="reason"/> says that only a person can make the connector sign in again. A refused
    /// credential is not named here: it starts a <see cref="ConnectorSignInHold"/>, and
    /// <see cref="SignInHold.AwaitsPerson"/> says when that one waits for a person.
    /// </summary>
    public static bool NeedsPerson(ConnectorSyncReason? reason) => reason
        is ConnectorSyncReason.SignInReconnectRequired
        or ConnectorSyncReason.SignInAccountActionRequired
        or ConnectorSyncReason.SignInSavedAccountUnusable
        or ConnectorSyncReason.OwnAddressNeedsOwnSecret
        or ConnectorSyncReason.GoogleHealthReconnectRequired
        or ConnectorSyncReason.GoogleHealthClientChanged;

    /// <inheritdoc />
    public Task SendAsync(
        IServiceProvider services, ConnectorNoticeName connector, DateTimeOffset runStartedAt, CancellationToken ct) =>
        GuardAsync(connector.Name, async () =>
        {
            var configurations = services.GetRequiredService<IConnectorConfigurationRepository>();
            if (await configurations.FindAsync(connector.Name, ct) is not { } row
                || (row.LastModified > runStartedAt && row.ModifiedBy != IConnectorConfigurationService.RuntimeModifiedBy))
                return;

            var standing = await ReadAsync(configurations, connector.Name, ct);
            if (standing is not { Answered: false })
            {
                standing = new Occurrence(time.GetUtcNow().ToUnixTimeMilliseconds(), Answered: false);
                if (!await WriteAsync(configurations, connector.Name, standing, ct))
                    return;
            }

            await TellOwnersAsync(
                services, connector,
                NoticeOf(connector, InAppNotificationType.ConnectorSignInNeeded, $"{standing.Since}") with
                {
                    Subtitle = NotificationLabel.ConnectorSignInNeededSubtitle,
                },
                ct);
        }, ct);

    /// <inheritdoc />
    /// <remarks>
    /// Reads the notices themselves and not only the occurrence, which goes with a deleted configuration or a
    /// cleared vendor state, and archives those of a person who is no longer an owner.
    /// </remarks>
    public Task EndAsync(
        IServiceProvider services, ConnectorNoticeName connector, CancellationToken ct, DateTime? signInExpiresAt = null) =>
        GuardAsync(connector.Name, async () =>
        {
            var ending = signInExpiresAt is { } end && end - time.GetUtcNow().UtcDateTime <= ExpiryNotice
                ? ExpiringNotice(connector, end)
                : null;
            var standing = await services.GetRequiredService<IInAppNotificationRepository>()
                .GetEveryonesActiveBySourceAsync(Source, ct);
            foreach (var notice in standing.Where(n => IsOf(connector, n) && n.SourceId != ending?.SourceId))
                await services.GetRequiredService<IInAppNotificationService>().ArchiveNotificationAsync(
                    notice.Id, NotificationArchiveReason.Completed, notice.UserId, ct);

            var configurations = services.GetRequiredService<IConnectorConfigurationRepository>();
            if (await configurations.FindAsync(connector.Name, ct) is { } row && HasOccurrence(row))
                await configurations.RemoveVendorStateAsync(connector.Name, ConnectorVendorStateKeys.SignInNotice, ct);

            if (ending is not null)
                await TellOwnersAsync(services, connector, ending, ct);
        }, ct);

    /// <summary>
    /// Marks the occurrence in <paramref name="written"/> as answered by the person who wrote the settings, if there
    /// is one.
    /// </summary>
    internal static async Task AnsweredAsync(
        IConnectorConfigurationRepository configurations, ConnectorConfigurationRecord written, CancellationToken ct)
    {
        if (HasOccurrence(written)
            && await ReadAsync(configurations, written.ConnectorName, ct) is { Answered: false } standing)
            await WriteAsync(configurations, written.ConnectorName, standing with { Answered = true }, ct);
    }

    private static bool HasOccurrence(ConnectorConfigurationRecord row) =>
        row.VendorStateJson?.Contains(ConnectorVendorStateKeys.SignInNotice, StringComparison.Ordinal) == true;

    private static OwnerNotice NoticeOf(ConnectorNoticeName connector, InAppNotificationType type, string occurrence)
    {
        var needed = type == InAppNotificationType.ConnectorSignInNeeded;
        return new OwnerNotice(
            Source, needed ? "connector_sign_in" : "connector_sign_in_expiring", type, $"{connector.Name}:{occurrence}",
            needed ? NotificationLabel.ConnectorSignInNeeded : NotificationLabel.ConnectorSignInExpiring,
            needed ? NotificationUrgency.Warn : NotificationUrgency.Info)
        {
            Metadata = new Dictionary<string, object> { [NotificationParameters.ConnectorName] = connector.DisplayName },
            Supersedes = n => IsOf(connector, n),
        };
    }

    /// <summary>The end itself names the occurrence, so a new sign-in with a later end is told of again.</summary>
    private static OwnerNotice ExpiringNotice(ConnectorNoticeName connector, DateTime end)
    {
        var notice = NoticeOf(connector, InAppNotificationType.ConnectorSignInExpiring, $"expires:{end.ToMills()}");
        notice.Metadata![NotificationParameters.SignInExpiresMills] = end.ToMills();
        return notice with { Subtitle = NotificationLabel.ConnectorSignInExpiringSubtitle };
    }

    private async Task TellOwnersAsync(
        IServiceProvider services, ConnectorNoticeName connector, OwnerNotice notice, CancellationToken ct)
    {
        var tenantId = services.GetRequiredService<ITenantAccessor>().TenantId;
        var owners = await services.GetRequiredService<ITenantOwnerResolver>().GetOwnerSubjectIdsAsync(tenantId, ct);
        if (owners.Count == 0)
            logger.LogWarning(
                "Tenant {TenantId} has no owner to tell that {ConnectorName} needs a person", tenantId, connector.Name);

        foreach (var owner in owners)
            await notices.ReconcileAsync(services, tenantId, owner, notice, clear: false, ct);
    }

    private static bool IsOf(ConnectorNoticeName connector, InAppNotification notice) =>
        notice.SourceId?.StartsWith($"{connector.Name}:", StringComparison.Ordinal) == true;

    private async Task GuardAsync(string connectorName, Func<Task> work, CancellationToken ct)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(
                ex, "Could not bring the sign-in notice of {ConnectorName} in line; the next run tries again", connectorName);
        }
    }

    private static async Task<Occurrence?> ReadAsync(
        IConnectorConfigurationRepository configurations, string connector, CancellationToken ct)
    {
        try
        {
            return (await configurations.GetVendorStateAsync(connector, ConnectorVendorStateKeys.SignInNotice, ct))
                .Deserialize<Occurrence>();
        }
        catch (JsonException)
        {
            return new Occurrence(0, Answered: true);
        }
    }

    private static Task<bool> WriteAsync(
        IConnectorConfigurationRepository configurations, string connector, Occurrence occurrence, CancellationToken ct) =>
        configurations.SetVendorStateAsync(
            connector, ConnectorVendorStateKeys.SignInNotice, JsonSerializer.SerializeToNode(occurrence)!, ct);

    private sealed record Occurrence(
        [property: JsonPropertyName("since")] long Since,
        [property: JsonPropertyName("answered")] bool Answered);
}
