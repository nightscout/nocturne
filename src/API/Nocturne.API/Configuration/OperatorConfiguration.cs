namespace Nocturne.API.Configuration;

public class OperatorConfiguration
{
    public const string SectionName = "Operator";

    /// <summary>
    /// Operator display name (e.g. "Nocturne.run"). When null, operator features are disabled.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Whether authenticated users can create their own tenants.
    /// SaaS operators set this to false to gate tenant creation behind billing.
    /// </summary>
    public bool AllowSelfServiceCreation { get; set; } = true;

    /// <summary>
    /// Optional webhook URL for custom slug validation.
    /// When configured, Nocturne POSTs { "slug": "xxx" } and expects { "isValid": bool, "message"?: string }.
    /// </summary>
    public string? SlugValidationWebhookUrl { get; set; }

    /// <summary>
    /// Optional webhook URL for custom username validation.
    /// When configured, Nocturne POSTs { "username": "xxx" } and expects { "isValid": bool, "message"?: string }.
    /// </summary>
    public string? UsernameValidationWebhookUrl { get; set; }

    /// <summary>
    /// Optional webhook URL that delivers account links by email. While it is unset Nocturne sends
    /// no account email, and recovery by email is neither offered nor accepted.
    /// When configured, Nocturne POSTs one JSON object per message and treats any 2xx answer as
    /// delivered:
    /// <code>
    /// {
    ///   "kind": "recovery" | "email_confirmation" | "sign_in_method_added",
    ///   "email": "the recipient address",
    ///   "link": "https://{slug}.{base domain}/auth/recovery?code=...",
    ///   "expiresAt": "2026-11-21T10:30:00Z",
    ///   "siteSlug": "the site's slug",
    ///   "siteDisplayName": "the site's display name",
    ///   "accountDisplayName": "the display name of the account the link is for",
    ///   "providerName": "the identity provider added, for sign_in_method_added only"
    /// }
    /// </code>
    /// The link is a bearer secret until it expires: the receiver must send it only to the address
    /// named and must not log it. A <c>sign_in_method_added</c> message is a notice that an identity
    /// provider was added to the account as a way to sign in: its link is the account page
    /// (<c>/settings/account</c>) with no code, and its <c>expiresAt</c> is null.
    /// </summary>
    public string? AccountLinkWebhookUrl { get; set; }

    /// <summary>
    /// Optional webhook URL that gives the referral link a public year-in-review page shows. While it is unset no
    /// public page shows a call to action. When configured, Nocturne POSTs once for each link a person makes:
    /// <code>
    /// { "tenantId": "...", "siteSlug": "the site's slug", "purpose": "wrapped" }
    /// </code>
    /// and stores <c>link</c> from a <c>200 { "link": "https://..." }</c> answer on the public link. Any other answer
    /// means no link. The link must be https on the base domain or a domain of <see cref="NotificationLinkDomains"/>.
    /// </summary>
    public string? ReferralLinkWebhookUrl { get; set; }

    /// <summary>
    /// Optional webhook URL told when a member who owns a site confirms their own email address: by
    /// following the confirmation link, by a provider sign-in that completed with the address
    /// verified, or by linking a provider whose verified address is the one on the account. While it
    /// is unset nothing is sent. When configured, Nocturne POSTs the confirmed address and the time it
    /// was confirmed as the account holds them when the message is sent:
    /// <code>
    /// { "subjectId": "...", "email": "the confirmed address", "confirmedAt": "2026-11-21T10:30:00.123456Z" }
    /// </code>
    /// and reads only the status of the answer. Delivery is best effort: it runs off the request, is
    /// tried a few times in this process and then given up and logged, and a restart drops what is
    /// pending. Messages can arrive out of order, so a receiver must drop one whose
    /// <c>confirmedAt</c> is older than the last it stored for that subject. Only an owner of a site
    /// is sent, since the people who own sites are the ones an operator bills. An address the
    /// operator sets or confirms through the admin API is not sent, so an operator that writes the
    /// address back on this call does not receive its own write. Like every operator webhook the
    /// request carries no credential of its own: the receiver authenticates it by a secret in the
    /// URL it configured here.
    /// </summary>
    public string? EmailConfirmedWebhookUrl { get; set; }

    /// <summary>
    /// Whether <paramref name="url"/> is unset or an absolute http or https URL, the only webhook
    /// targets a delivery can reach. Checked when the options bind, so a bad value stops startup.
    /// </summary>
    public static bool IsUnsetOrAbsoluteHttpUrl(string? url) =>
        string.IsNullOrWhiteSpace(url)
        || (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps));

    public OperatorSupportConfiguration Support { get; set; } = new();

    /// <summary>
    /// The domains a notice the operator sends to a tenant may link to; a subdomain of one is
    /// allowed too. Empty means the domains of <see cref="OperatorSupportConfiguration.AccountBilling"/>
    /// and <see cref="OperatorSupportConfiguration.AccountPortal"/>.
    /// </summary>
    public List<string> NotificationLinkDomains { get; set; } = [];

    /// <summary>
    /// The domains an operator notice may link to: <see cref="NotificationLinkDomains"/>, or when it is
    /// empty the hosts of the support URLs. Empty when neither is configured, so no link is allowed.
    /// </summary>
    public IReadOnlyList<string> ResolveNotificationLinkDomains()
    {
        if (NotificationLinkDomains.Any(d => !string.IsNullOrWhiteSpace(d)))
            return NotificationLinkDomains.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim()).ToList();

        return new[] { Support.AccountBilling?.Url, Support.AccountPortal?.Url }
            .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null)
            .OfType<string>()
            .Where(host => host.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

public class OperatorSupportConfiguration
{
    public OperatorSupportChannelConfiguration? AccountBilling { get; set; }

    public OperatorAccountPortalConfiguration? AccountPortal { get; set; }
}

/// <summary>
/// A page the operator hosts for managing the account. Only ever opened in a browser, so it has
/// no mode: an operator whose <see cref="OperatorSupportConfiguration.AccountBilling"/> is an API
/// endpoint still has somewhere to send a visitor.
/// </summary>
public class OperatorAccountPortalConfiguration
{
    public string Url { get; set; } = "";

    /// <summary>
    /// Optional button/link text. Falls back to "Contact {Operator.Name}".
    /// </summary>
    public string? Label { get; set; }
}

public class OperatorSupportChannelConfiguration
{
    /// <summary>
    /// "Redirect" opens the URL in a new tab. "Api" POSTs the issue payload to the URL.
    /// </summary>
    public OperatorSupportMode Mode { get; set; }

    /// <summary>
    /// The operator's support URL (redirect target or API endpoint).
    /// </summary>
    public string Url { get; set; } = "";

    /// <summary>
    /// Optional button/link text. Falls back to "Contact {Operator.Name}".
    /// </summary>
    public string? Label { get; set; }
}

public enum OperatorSupportMode
{
    Redirect,
    Api,
}
