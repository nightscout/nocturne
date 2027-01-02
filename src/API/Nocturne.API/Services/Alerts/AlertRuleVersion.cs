using System.Security.Cryptography;
using System.Text.Json;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Names what the rule editor writes back whole: two reads of a rule have one version when a save made from the first
/// would undo nothing of the second. The row's <c>updated_at</c> does not tell, as adding a channel leaves it.
/// </summary>
internal static class AlertRuleVersion
{
    public static string Of(AlertRuleRecord record)
    {
        var rule = record.Rule;
        var written = JsonSerializer.SerializeToUtf8Bytes(new
        {
            rule.Name,
            record.Description,
            record.ReviewReason,
            rule.ConditionType,
            rule.ConditionParams,
            record.IsEnabled,
            rule.SortOrder,
            rule.Severity,
            rule.AllowThroughDnd,
            rule.AutoResolveEnabled,
            rule.AutoResolveParams,
            rule.OnUnknown,
            rule.GlucoseFreshnessMinutes,
            rule.Renotify,
            rule.ClientConfiguration,
            Supersedes = (rule.Supersedes ?? []).Order(),
            Channels = record.Channels.OrderBy(c => c.SortOrder).ThenBy(c => c.Id)
                .Select(c => new { c.Id, c.ChannelType, c.Destination, c.DestinationLabel, c.Metadata, c.FromLevel, c.SendsFollowUps }),
        });
        return Convert.ToHexStringLower(SHA256.HashData(written));
    }
}
