using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Services.Notifications;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.API.Services.Connectors;

/// <summary>Tells the owners of a tenant that a connector gets no data until a person acts on its sign-in.</summary>
public interface IConnectorSignInNotices
{
    /// <summary>
    /// Sends each owner the notice for <paramref name="connector"/>, once until <see cref="EndAsync"/> or a
    /// person's write of the connector's settings. <paramref name="services"/> is a scope of the tenant.
    /// </summary>
    Task SendAsync(IServiceProvider services, ConnectorNoticeName connector, CancellationToken ct);

    /// <summary>Archives the notice of <paramref name="connector"/>, for a connector that signed in or was turned off.</summary>
    Task EndAsync(IServiceProvider services, ConnectorNoticeName connector, CancellationToken ct);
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

    private const string LedgerKind = "connector_sign_in";

    /// <summary>
    /// Whether <paramref name="reason"/> says that only a person can make the connector sign in again. A refused
    /// credential is not named here: it starts a <see cref="ConnectorSignInHold"/>, and
    /// <see cref="SignInHold.AwaitsPerson"/> says when that one waits for a person.
    /// </summary>
    public static bool NeedsPerson(ConnectorSyncReason? reason) => reason
        is ConnectorSyncReason.SignInReconnectRequired
        or ConnectorSyncReason.SignInAccountActionRequired
        or ConnectorSyncReason.SignInSavedAccountUnusable
        or ConnectorSyncReason.GoogleHealthReconnectRequired
        or ConnectorSyncReason.GoogleHealthClientChanged;

    /// <inheritdoc />
    public Task SendAsync(IServiceProvider services, ConnectorNoticeName connector, CancellationToken ct) =>
        GuardAsync(connector, async () =>
        {
            var configurations = services.GetRequiredService<IConnectorConfigurationRepository>();
            var stored = await ReadAsync(configurations, connector.Name, ct);
            if (stored is not { Answered: false })
            {
                stored = new Occurrence(time.GetUtcNow().ToUnixTimeMilliseconds(), Answered: false);
                if (!await WriteAsync(configurations, connector.Name, stored, ct))
                    return;
            }

            await ReconcileAsync(services, connector, NoticeOf(connector, stored.Since), clear: false, ct);
        }, ct);

    /// <inheritdoc />
    public Task EndAsync(IServiceProvider services, ConnectorNoticeName connector, CancellationToken ct) =>
        GuardAsync(connector, async () =>
        {
            var configurations = services.GetRequiredService<IConnectorConfigurationRepository>();
            if (await configurations.FindAsync(connector.Name, ct) is { } row && !HasOccurrence(row))
                return;

            // With no row there is nothing to read: the configuration was deleted with the notice standing.
            await ReconcileAsync(services, connector, NoticeOf(connector, since: 0), clear: true, ct);
            await configurations.RemoveVendorStateAsync(connector.Name, ConnectorVendorStateKeys.SignInNotice, ct);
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

    private static OwnerNotice NoticeOf(ConnectorNoticeName connector, long since)
    {
        var ofConnector = $"{connector.Name}:";
        var type = InAppNotificationType.ConnectorSignInNeeded.ToWireString();
        return new OwnerNotice(
            Source, LedgerKind, InAppNotificationType.ConnectorSignInNeeded, $"{ofConnector}{since}",
            NotificationLabel.ConnectorSignInNeeded, NotificationUrgency.Warn)
        {
            Subtitle = NotificationLabel.ConnectorSignInNeededSubtitle,
            Metadata = new Dictionary<string, object> { [NotificationParameters.ConnectorName] = connector.DisplayName },
            Supersedes = n => n.Type == type && n.SourceId?.StartsWith(ofConnector, StringComparison.Ordinal) == true,
        };
    }

    private async Task ReconcileAsync(
        IServiceProvider services, ConnectorNoticeName connector, OwnerNotice notice, bool clear, CancellationToken ct)
    {
        var tenantId = services.GetRequiredService<ITenantAccessor>().TenantId;
        var owners = await services.GetRequiredService<ITenantOwnerResolver>().GetOwnerSubjectIdsAsync(tenantId, ct);
        if (owners.Count == 0 && !clear)
            logger.LogWarning(
                "Tenant {TenantId} has no owner to tell that {ConnectorName} needs a person", tenantId, connector.Name);

        foreach (var owner in owners)
            await notices.ReconcileAsync(services, tenantId, owner, notice, clear, ct);
    }

    private async Task GuardAsync(ConnectorNoticeName connector, Func<Task> work, CancellationToken ct)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(
                ex, "Could not bring the sign-in notice of {ConnectorName} in line; the next run tries again", connector.Name);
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
