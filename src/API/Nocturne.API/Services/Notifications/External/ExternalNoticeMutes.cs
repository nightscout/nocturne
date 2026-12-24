using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Notifications.External;

/// <summary>
/// The senders outside Nocturne whose notices can reach a member, and which of them the member muted.
/// <see cref="IExternalNotificationService"/> applies a mute to each send.
/// </summary>
public interface IExternalNoticeMutes
{
    /// <summary>
    /// The operator, and each app that can send to the member: one the member granted, or one an owner or an
    /// administrator granted. An app another member granted reaches only that member, so it is not named here.
    /// </summary>
    Task<IReadOnlyList<ExternalNoticeSenderSetting>> ListAsync(Guid subjectId, CancellationToken ct);

    /// <summary>Mutes a sender, or ends the mute.</summary>
    /// <returns>False, with nothing stored, when the sender to mute is not in <see cref="ListAsync"/>.</returns>
    Task<bool> SetMutedAsync(Guid subjectId, ExternalNoticeSenderKind kind, string senderId, bool muted, CancellationToken ct);
}

public sealed class ExternalNoticeMutes(
    IExternalNoticeMuteRepository mutes,
    IOAuthGrantRepository grants,
    ITenantMembershipRepository memberships,
    ITenantAccessor tenant,
    IOptions<OperatorConfiguration> operatorOptions,
    TimeProvider clock) : IExternalNoticeMutes
{
    public async Task<IReadOnlyList<ExternalNoticeSenderSetting>> ListAsync(Guid subjectId, CancellationToken ct)
    {
        var muted = await mutes.GetMutedSendersAsync(subjectId, ct);
        var senders = await SendersAsync(subjectId, ct);
        return [.. senders.Select(s => new ExternalNoticeSenderSetting(s.Kind, s.Id, s.Name, muted.Contains((WireKind(s.Kind), s.Id))))];
    }

    public async Task<bool> SetMutedAsync(
        Guid subjectId, ExternalNoticeSenderKind kind, string senderId, bool muted, CancellationToken ct)
    {
        if (muted && !(await SendersAsync(subjectId, ct)).Any(s => s.Kind == kind && s.Id == senderId))
            return false;

        await mutes.SetMutedAsync(subjectId, WireKind(kind), senderId, muted, ct);
        return true;
    }

    private static string WireKind(ExternalNoticeSenderKind kind) => EnumWireNames<ExternalNoticeSenderKind>.Of(kind);

    private async Task<IReadOnlyList<(ExternalNoticeSenderKind Kind, string Id, string Name)>> SendersAsync(
        Guid subjectId, CancellationToken ct)
    {
        var senders = new List<(ExternalNoticeSenderKind Kind, string Id, string Name)>();
        if (operatorOptions.Value.Name is { } name && !string.IsNullOrWhiteSpace(name))
            senders.Add((ExternalNoticeSenderKind.Operator, ExternalNotificationSender.OperatorId, name.Trim()));

        var now = clock.GetUtcNow().UtcDateTime;
        var reachesEveryone = (await memberships.ListLivePeopleAsync(tenant.TenantId, now, ct))
            .Where(p => ExternalNotificationService.MayNameAnAudience(p))
            .Select(p => p.SubjectId)
            .ToHashSet();
        var apps = (await grants.ListUnrevokedAppGrantsAsync(ct))
            .Where(g => g.Client is not null
                && (g.ExpiresAt is null || g.ExpiresAt > now)
                && Scope.Satisfies(g.Scopes, Scope.NotificationsSend)
                && (g.SubjectId == subjectId || reachesEveryone.Contains(g.SubjectId)))
            .DistinctBy(g => g.Client!.ClientId)
            .Select(g => (ExternalNoticeSenderKind.App, g.Client!.ClientId, g.Client.DisplayName ?? g.Client.ClientId))
            .OrderBy(a => a.Item3, StringComparer.OrdinalIgnoreCase);
        senders.AddRange(apps);
        return senders;
    }
}
