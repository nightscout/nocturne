namespace Nocturne.Core.Contracts.Platform;

/// <summary>
/// The operator's referral link for a tenant's billing account, asked for once when a public year-in-review link is
/// made and stored on it, so a public view never reaches the operator.
/// </summary>
/// <remarks>
/// The request names the tenant and its slug only: no subject and no health data. The credit goes to the tenant's
/// billing account, whoever makes the link.
/// </remarks>
public interface IReferralLinkSource
{
    /// <summary>
    /// The referral link for <paramref name="tenantId"/>, or null when the instance has no referral webhook, the
    /// operator has no link for the account, or the answer is not an <c>https</c> link on a domain of the instance.
    /// Never throws for a failed call: making a link does not depend on it.
    /// </summary>
    Task<string?> GetLinkAsync(Guid tenantId, string siteSlug, CancellationToken ct);
}
