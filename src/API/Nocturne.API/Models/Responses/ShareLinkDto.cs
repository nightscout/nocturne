namespace Nocturne.API.Models.Responses;

/// <summary>
/// Current state of a tenant's single public share link.
/// </summary>
public class ShareLinkDto
{
    /// <summary>Whether a public share link is currently active.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The full share URL, carrying the token in the clear. Returned only by the calls that
    /// generate and reveal the link, never by the plain read, so it does not ride along on every
    /// page load of the sharing settings.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>
    /// The share URL with the token replaced by bullets, e.g.
    /// <c>https://••••••••••••••••.share.example.com</c>. Null when no link is active. Shows the
    /// owner that a link exists, and its shape, without the secret crossing the wire.
    /// </summary>
    public string? RedactedUrl { get; set; }

    /// <summary>
    /// Whether <see cref="Url"/> can be produced for this link. A reveal reports this from what it
    /// actually found; every other call can only read the columns, which cannot see the
    /// changed-key case, so a true here is a guess until a reveal settles it. The cases are listed
    /// on <c>TenantRecord.ShareTokenEncrypted</c>.
    /// </summary>
    public bool CanReveal { get; set; }

    /// <summary>
    /// When true the public view shows full history; when false, only the last 24 hours. False while no link is
    /// active, since a new link starts with the last 24 hours whatever the one before it showed.
    /// </summary>
    public bool FullHistory { get; set; }

    /// <summary>
    /// The data categories anonymous viewers can see, as read-permission atoms (e.g. glucose.read).
    /// A subset of <see cref="Nocturne.Core.Models.Authorization.Scope.PublicShareScopes"/>.
    /// Empty means the link is live but nothing is shared yet.
    /// </summary>
    public List<string> Scopes { get; set; } = [];

    /// <summary>
    /// Every category a public link may share: <see cref="Nocturne.Core.Models.Authorization.Scope.PublicShareScopes"/>.
    /// </summary>
    public List<string> ShareableScopes { get; set; } =
        [.. Nocturne.Core.Models.Authorization.Scope.PublicShareScopes.Order(StringComparer.Ordinal)];

    /// <summary>
    /// The data categories a new link shares when public access is turned on:
    /// <see cref="Nocturne.Core.Models.Authorization.Scope.DefaultPublicShareScopes"/>. Making a new link while one is
    /// active keeps <see cref="Scopes"/> instead.
    /// </summary>
    public List<string> NewLinkScopes { get; set; } =
        [.. Nocturne.Core.Models.Authorization.Scope.DefaultPublicShareScopes];

    /// <summary>
    /// When the link that is on was made, or null while none is. A URL of a link made at another time has stopped
    /// working.
    /// </summary>
    public DateTime? LinkCreatedAt { get; set; }

    /// <summary>When the share link was last accessed, or null if never (or not yet recorded).</summary>
    public DateTime? LastAccessedAt { get; set; }

    /// <summary>
    /// When the caller's own access ends, or null when it does not. A caller whose access ends
    /// cannot change the link. Set by the plain read only.
    /// </summary>
    public DateTime? CallerAccessEndsAt { get; set; }

    /// <summary>
    /// Whether the caller can give only the last 24 hours while the link shares full history, so they may
    /// take a category away from it but not add one. Set by the plain read only.
    /// </summary>
    public bool CallerMayNotAddScopes { get; set; }

    /// <summary>
    /// The categories of <see cref="ShareableScopes"/> that the caller cannot share, since a caller can only share the
    /// categories they can read. While the link shares one of them, or a new link would, the caller cannot show the
    /// link, make a new one or give it full history. Set by the plain read only.
    /// </summary>
    public List<string> CallerMayNotShareScopes { get; set; } = [];
}
