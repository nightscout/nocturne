using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Models;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;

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
    Task<bool> SetMutedAsync(Guid subjectId, ExternalSenderKind kind, string senderId, bool muted, CancellationToken ct);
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
        var people = await PeopleAsync(ct);
        var member = people.FirstOrDefault(p => p.SubjectId == subjectId);
        return
        [
            .. (await SendersAsync(subjectId, people, ct)).Select(s => new ExternalNoticeSenderSetting(
                s.Kind, s.Id, s.Name, muted.Contains((WireKind(s.Kind), s.Id)),
                member is not null && ExternalNotificationService.RemindsInSpiteOfAMute(s.Kind, member))),
        ];
    }

    public async Task<bool> SetMutedAsync(
        Guid subjectId, ExternalSenderKind kind, string senderId, bool muted, CancellationToken ct)
    {
        if (muted && !(await SendersAsync(subjectId, await PeopleAsync(ct), ct)).Any(s => s.Kind == kind && s.Id == senderId))
            return false;

        await mutes.SetMutedAsync(subjectId, WireKind(kind), senderId, muted, ct);
        return true;
    }

    private static string WireKind(ExternalSenderKind kind) => EnumWireNames<ExternalSenderKind>.Of(kind);

    private Task<IReadOnlyList<TenantMemberRecord>> PeopleAsync(CancellationToken ct) =>
        memberships.ListLivePeopleAsync(tenant.TenantId, clock.GetUtcNow().UtcDateTime, ct);

    private async Task<IReadOnlyList<(ExternalSenderKind Kind, string Id, string Name)>> SendersAsync(
        Guid subjectId, IReadOnlyList<TenantMemberRecord> people, CancellationToken ct)
    {
        var senders = new List<(ExternalSenderKind Kind, string Id, string Name)>();
        if (operatorOptions.Value.Name is { } name && !string.IsNullOrWhiteSpace(name))
            senders.Add((ExternalSenderKind.Operator, ExternalNotificationSender.OperatorId, name.Trim()));

        var now = clock.GetUtcNow().UtcDateTime;
        var reachesEveryone = people
            .Where(ExternalNotificationService.ReachesOtherMembers)
            .Select(p => p.SubjectId)
            .ToHashSet();
        var apps = (await grants.ListUnrevokedAppGrantsAsync(ct))
            .Where(g => g.Client is not null
                && (g.ExpiresAt is null || g.ExpiresAt > now)
                && Scope.Satisfies(g.Scopes, Scope.NotificationsSend)
                && (g.SubjectId == subjectId || reachesEveryone.Contains(g.SubjectId)))
            .Select(g => (
                Kind: ExternalSenderKind.App,
                Id: ExternalNotificationSender.AppMuteId(
                    g.ClientIdentity != OAuthClientIdentity.SelfRegistered, g.Client!.SoftwareId, g.Client.ClientId),
                Name: ExternalNotificationSender.AppName(g.Client.DisplayName, g.Client.ClientName, g.Client.ClientId)))
            .DistinctBy(a => a.Id)
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase);
        senders.AddRange(apps);
        return senders;
    }
}
