using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Notifications.External;
using Nocturne.Core.Contracts.Platform;

namespace Nocturne.API.Services.Platform;

/// <summary>
/// Asks <see cref="OperatorConfiguration.ReferralLinkWebhookUrl"/> for the tenant's referral link:
/// <c>POST { tenantId, siteSlug, purpose: "wrapped" }</c>, answered <c>200 { link }</c> or anything else for none.
/// </summary>
/// <remarks>
/// The answer goes on a public page, so it is taken only as an <c>https</c> link with no user information, at most
/// <see cref="MaxLinkLength"/> characters, whose host is the instance's base domain or one of the domains operator
/// notices may link to. The log names the outcome only, never the slug or the link.
/// </remarks>
public sealed class OperatorWebhookReferralLinkSource(
    IHttpClientFactory clients,
    IOptions<OperatorConfiguration> operatorConfig,
    IOptions<BaseDomainOptions> baseDomain,
    ILogger<OperatorWebhookReferralLinkSource> logger) : IReferralLinkSource
{
    public const int MaxLinkLength = 256;

    /// <summary>The purpose the webhook is told, so one webhook can serve other public pages later.</summary>
    public const string WrappedPurpose = "wrapped";

    public async Task<string?> GetLinkAsync(Guid tenantId, string siteSlug, CancellationToken ct)
    {
        var config = operatorConfig.Value;
        if (string.IsNullOrWhiteSpace(config.ReferralLinkWebhookUrl))
            return null;

        var answer = await OperatorWebhook.PostAsync<ReferralLinkAnswer>(
            clients.CreateClient(OperatorWebhook.ReferralLinkClient),
            config.ReferralLinkWebhookUrl,
            new { tenantId, siteSlug, purpose = WrappedPurpose },
            ct);

        if (answer.Outcome != OperatorWebhookOutcome.Answered)
        {
            logger.LogInformation(
                "Referral link webhook gave no link: {Outcome} {StatusCode} {Detail}",
                answer.Outcome, answer.StatusCode, answer.Detail);
            return null;
        }

        var link = Accept(answer.Value?.Link, baseDomain.Value.BaseDomain, config.ResolveNotificationLinkDomains());
        if (link is null)
            logger.LogWarning("Referral link webhook answered a link that is not an https link on a domain of the instance");
        return link;
    }

    /// <summary><paramref name="link"/> when a public page may show it, else null. See the remarks on the type.</summary>
    public static string? Accept(string? link, string baseDomain, IReadOnlyList<string> linkDomains)
    {
        if (link is null || link.Length > MaxLinkLength || ExternalNotificationRules.ParseHttpsUrl(link) is not { } url)
            return null;

        var baseHost = baseDomain.Split(':')[0];
        var onBase = baseHost.Length > 0 && string.Equals(url.IdnHost.TrimEnd('.'), baseHost, StringComparison.OrdinalIgnoreCase);
        var onDomain = onBase || ExternalNotificationRules.IsOnDomain(url, linkDomains);
        return onDomain && url.AbsoluteUri.Length <= MaxLinkLength ? url.AbsoluteUri : null;
    }

    private sealed record ReferralLinkAnswer(string? Link);
}
