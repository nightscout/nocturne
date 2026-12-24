using System.Globalization;
using System.Text.RegularExpressions;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Notifications.External;

/// <summary>
/// What an external notice may hold, and what a sender may link it to.
/// </summary>
public static partial class ExternalNotificationRules
{
    public const int MaxKeyLength = 100;

    public const int MaxTitleLength = 120;

    public const int MaxBodyLength = 500;

    public const int MaxLinkLabelLength = 40;

    public const int MaxLinkUrlLength = 2048;

    /// <summary>How long a notice stays in the tray when the sender names no expiry.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(30);

    /// <summary>The latest expiry a sender may name, from the time of the send.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(90);

    [GeneratedRegex(@"^[A-Za-z0-9._:\-]+$")]
    private static partial Regex KeyPattern();

    /// <summary>Whether <paramref name="key"/> is a key a sender may use.</summary>
    public static bool IsValidKey(string? key) =>
        !string.IsNullOrEmpty(key) && key.Length <= MaxKeyLength && KeyPattern().IsMatch(key);

    /// <summary>
    /// Checks the request's text, link and expiry, and gives the expiry the notice is stored with.
    /// </summary>
    /// <param name="linkDomains">The domains the sender may link to; empty allows no link.</param>
    /// <returns>The refusal, or null when the request may be sent.</returns>
    public static ExternalNotificationRefusal? Validate(
        ExternalNotificationRequest request,
        IReadOnlyCollection<string> linkDomains,
        DateTime now,
        out DateTime expiresAt)
    {
        expiresAt = now + DefaultLifetime;

        if (!IsValidKey(request.Key))
        {
            return ExternalNotificationRefusal.BadRequest(
                "invalid_key",
                $"The key must be 1 to {MaxKeyLength} letters, digits, '.', '_', ':' or '-'.");
        }

        if (!IsValidText(request.Title, MaxTitleLength, allowLineBreaks: false))
        {
            return ExternalNotificationRefusal.BadRequest(
                "invalid_title",
                $"The title must be 1 to {MaxTitleLength} characters of text on one line{InEachLanguage}");
        }

        if (!IsValidText(request.Body, MaxBodyLength, allowLineBreaks: true))
        {
            return ExternalNotificationRefusal.BadRequest(
                "invalid_body",
                $"The body must be 1 to {MaxBodyLength} characters of text{InEachLanguage}");
        }

        if (request.Link is { } link)
        {
            if (!IsValidText(link.Label, MaxLinkLabelLength, allowLineBreaks: false))
            {
                return ExternalNotificationRefusal.BadRequest(
                    "invalid_link",
                    $"The link label must be 1 to {MaxLinkLabelLength} characters of text on one line{InEachLanguage}");
            }

            if (ParseHttpsUrl(link.Url) is not { } url)
            {
                return ExternalNotificationRefusal.BadRequest(
                    "invalid_link",
                    $"The link must be an absolute https URL of at most {MaxLinkUrlLength} characters, with no user name or password.");
            }

            if (!IsOnDomain(url, linkDomains))
            {
                return ExternalNotificationRefusal.BadRequest(
                    "link_domain_not_allowed",
                    linkDomains.Count == 0
                        ? "This sender has no domain it may link to."
                        : "The link is not on a domain this sender may link to.");
            }
        }

        if (request.ExpiresAt is { } requested)
        {
            var at = requested.UtcDateTime;
            if (at <= now || at > now + MaxLifetime)
            {
                return ExternalNotificationRefusal.BadRequest(
                    "invalid_expiry",
                    $"The expiry must be in the future and at most {MaxLifetime.TotalDays:0} days from now.");
            }

            expiresAt = at;
        }

        return null;
    }

    /// <summary>
    /// Checks the urgency the sender asks for, and gives the urgency the notice is sent with:
    /// information when the request names none.
    /// </summary>
    /// <param name="highest">The most this sender may ask for (<see cref="ExternalNotificationSender.HighestUrgency"/>).</param>
    /// <returns>The refusal, or null when the notice may be sent with <paramref name="urgency"/>.</returns>
    public static ExternalNotificationRefusal? ValidateUrgency(
        ExternalNotificationUrgency? requested,
        ExternalNotificationUrgency highest,
        out ExternalNotificationUrgency urgency)
    {
        urgency = requested ?? ExternalNotificationUrgency.Info;

        // The JSON converter also reads a number, which need not name a level.
        if (!Enum.IsDefined(urgency))
        {
            urgency = ExternalNotificationUrgency.Info;
            return ExternalNotificationRefusal.BadRequest("invalid_urgency", "The urgency must be info or warn.");
        }

        if (urgency > highest)
        {
            urgency = ExternalNotificationUrgency.Info;
            return ExternalNotificationRefusal.BadRequest(
                "urgency_not_allowed", "Only the operator may send a notice more urgent than info.");
        }

        return null;
    }

    private const string InEachLanguage =
        ", or an object with such a text for each language code, such as 'en' or 'pt-BR', each code once.";

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{1,8})*\z")]
    private static partial Regex LanguagePattern();

    /// <summary>
    /// Whether <paramref name="text"/> is a plain text, or has at least one language, each named once by a
    /// language code, and every text in it obeys <see cref="IsPlainText"/>.
    /// </summary>
    private static bool IsValidText(LocalizedText? text, int maxLength, bool allowLineBreaks) =>
        text is not null
        && (text.Plain is not null || text.ByLanguage.Count > 0)
        && text.ByLanguage.All(entry => LanguagePattern().IsMatch(entry.Key))
        && text.ByLanguage.DistinctBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase).Count() == text.ByLanguage.Count
        && text.Texts.All(t => IsPlainText(t, maxLength, allowLineBreaks));

    /// <summary>
    /// Whether <paramref name="text"/> has 1 to <paramref name="maxLength"/> characters, is not only
    /// white space, and holds no control character other than a line break where one is allowed.
    /// </summary>
    public static bool IsPlainText(string? text, int maxLength, bool allowLineBreaks)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > maxLength)
            return false;

        return !text
            .Where(c => !(allowLineBreaks && c is '\n' or '\r'))
            .Any(c => char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
    }

    /// <summary><see cref="HttpsUrl.Parse"/>, for a value of at most <see cref="MaxLinkUrlLength"/> characters.</summary>
    public static Uri? ParseHttpsUrl(string? value) =>
        value is { Length: <= MaxLinkUrlLength } ? HttpsUrl.Parse(value) : null;

    /// <summary>
    /// Whether the URL's host is one of <paramref name="domains"/> or a subdomain of one. Hosts and
    /// domains compare in their ASCII form, without case.
    /// </summary>
    public static bool IsOnDomain(Uri url, IEnumerable<string> domains)
    {
        var host = url.IdnHost.TrimEnd('.').ToLowerInvariant();
        return domains
            .Select(NormalizeDomain)
            .OfType<string>()
            .Any(domain => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal));
    }

    /// <summary>
    /// The domains an app may link to: the hosts of its https redirect URIs, leaving out loopback
    /// hosts and IP addresses, which name no site the app owns.
    /// </summary>
    public static IReadOnlyList<string> AppLinkDomains(IEnumerable<string> redirectUris) =>
        redirectUris
            .Select(ParseHttpsUrl)
            .OfType<Uri>()
            .Where(uri => !uri.IsLoopback && uri.HostNameType == UriHostNameType.Dns)
            .Select(uri => uri.IdnHost.TrimEnd('.').ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static string? NormalizeDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            return null;

        var trimmed = domain.Trim().TrimEnd('.');
        if (trimmed.Contains("://", StringComparison.Ordinal))
            return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ? uri.IdnHost.ToLowerInvariant() : null;

        try
        {
            return new IdnMapping().GetAscii(trimmed).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>Why a send or a withdrawal was refused, as the HTTP problem the caller gets.</summary>
/// <param name="StatusCode">The HTTP status.</param>
/// <param name="Error">The machine-readable code, the problem's <c>error</c> extension.</param>
/// <param name="Detail">What the caller reads.</param>
/// <param name="RetryAfter">For a rate limit, when the caller may send again.</param>
public sealed record ExternalNotificationRefusal(int StatusCode, string Error, string Detail, TimeSpan? RetryAfter = null)
{
    public static ExternalNotificationRefusal BadRequest(string error, string detail) =>
        new(StatusCodes.Status400BadRequest, error, detail);

    public static readonly ExternalNotificationRefusal TenantNotFound =
        new(StatusCodes.Status404NotFound, "tenant_not_found", "No tenant has this id.");

    public static readonly ExternalNotificationRefusal TenantInactive =
        new(StatusCodes.Status409Conflict, "tenant_inactive", "Tenant is not active");
}

/// <summary>A send or a withdrawal: its result, or why it was refused.</summary>
public sealed record ExternalNotificationOutcome<T>(T? Result, ExternalNotificationRefusal? Refusal)
    where T : class
{
    public static ExternalNotificationOutcome<T> Done(T result) => new(result, null);

    public static ExternalNotificationOutcome<T> Refused(ExternalNotificationRefusal refusal) => new(null, refusal);
}
