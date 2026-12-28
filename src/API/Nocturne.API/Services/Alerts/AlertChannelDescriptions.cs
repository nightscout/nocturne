using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>A stored channel, its response, and whether it delivers.</summary>
internal sealed record JudgedChannel(
    AlertRuleChannelSnapshot Channel, AlertRuleChannelResponse Response, AlertChannelVerdict Verdict);

/// <summary>
/// What the rule editor and the setup hub tell a caller who may edit alert rules about the people
/// behind a channel. Only such a caller may be given it, since it names other members.
/// </summary>
internal static class AlertChannelDescriptions
{
    /// <summary>
    /// Sets the member a channel without a recipient goes to, who added a stamped channel and when it
    /// stops, and who an <c>in_app</c> channel is sent to. People are named as
    /// <see cref="PeopleNames.OfAsync"/> names them.
    /// </summary>
    public static async Task DescribeAsync(
        IReadOnlyList<JudgedChannel> judged,
        Guid tenantId,
        DateTime now,
        ITenantMembershipRepository members,
        ISubjectRepository subjects,
        CancellationToken ct)
    {
        var named = judged
            .SelectMany(d => new[]
            {
                d.Verdict.State == AlertChannelState.NoRecipient ? d.Verdict.MemberSubjectId : null,
                d.Verdict.TypedIn ? d.Channel.AddedBySubjectId : null,
            })
            .OfType<Guid>()
            .ToHashSet();
        var names = await PeopleNames.OfAsync(members, subjects, tenantId, named, ct);

        foreach (var (channel, response, verdict) in judged)
        {
            response.MemberName = verdict is { State: AlertChannelState.NoRecipient, MemberSubjectId: { } member }
                ? names.GetValueOrDefault(member)
                : null;
            response.TypedIn = verdict.TypedIn;
            if (!verdict.TypedIn) continue;
            response.AddedByName = channel.AddedBySubjectId is { } adder ? names.GetValueOrDefault(adder) : null;
            response.StopsAt = channel.StopsAt;
        }

        var inApp = judged.Select(d => d.Response).Where(c => c.ChannelType == ChannelType.InApp).ToList();
        if (inApp.Count == 0)
            return;

        var recipients = await InAppRecipients.ListAsync(members, tenantId, now, ct);
        foreach (var channel in inApp)
        {
            Guid? subjectId = Guid.TryParse(channel.Destination, out var parsed) ? parsed : null;
            string? name = null;
            var canReceive = subjectId is { } id && recipients.TryGetValue(id, out name);
            channel.Recipient = new InAppRecipientResponse
            {
                SubjectId = subjectId,
                Name = name,
                CanReceive = canReceive,
            };
        }
    }
}
