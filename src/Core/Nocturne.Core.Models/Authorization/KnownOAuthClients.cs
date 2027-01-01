namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// Well-known diabetes app directory. Ships bundled with Nocturne and updates
/// with releases. Provides the identity a dynamic registration receives when its
/// redirect URIs prove it is the app it names.
/// </summary>
/// <seealso cref="KnownClientEntry"/>
/// <seealso cref="Scope"/>
public static class KnownOAuthClients
{
    /// <summary>
    /// Bundled known client entries keyed on reverse-DNS software_id.
    /// </summary>
    public static readonly IReadOnlyList<KnownClientEntry> Entries = new List<KnownClientEntry>
    {
        new()
        {
            // iOS bundle id is org.nightscout.$(DEVELOPMENT_TEAM).trio; the team segment
            // varies per build, so the stable software_id is the team-independent base.
            SoftwareId = "org.nightscout.trio",
            DisplayName = "Trio",
            Homepage = "https://triodocs.org",
            LogoUri = "/logos/trio.jpg",
            RedirectUris = ["org.nightscout.trio://oauth/callback"],
            TypicalScopes =
            [
                Scope.GlucoseReadWrite,
                Scope.TreatmentsReadWrite,
                Scope.DevicesReadWrite,
                Scope.TherapyReadWrite,
            ],
        },
        new()
        {
            // Real Android applicationId (Play Store / APK identity).
            SoftwareId = "com.eveningoutpost.dexdrip",
            DisplayName = "xDrip+",
            Homepage = "https://github.com/NightscoutFoundation/xDrip",
            LogoUri = "/logos/xdrip.jpg",
            RedirectUris = ["com.eveningoutpost.dexdrip://oauth/callback"],
            TypicalScopes =
            [
                Scope.GlucoseReadWrite,
                Scope.TreatmentsReadWrite,
                Scope.DevicesReadWrite,
                Scope.HeartRateReadWrite,
                Scope.StepCountReadWrite,
            ],
        },
        new()
        {
            SoftwareId = "org.loopkit.loop",
            DisplayName = "Loop",
            Homepage = "https://loopkit.github.io/loopdocs/",
            LogoUri = "/logos/loop.png",
            RedirectUris = ["org.loopkit.loop://oauth/callback"],
            TypicalScopes =
            [
                Scope.GlucoseReadWrite,
                Scope.TreatmentsReadWrite,
                Scope.DevicesReadWrite,
                Scope.TherapyReadWrite,
            ],
        },
        new()
        {
            // Real Android applicationId. (app.aaps is only the new internal source
            // namespace; the installed package id remains info.nightscout.androidaps.)
            SoftwareId = "info.nightscout.androidaps",
            DisplayName = "AAPS",
            Homepage = "https://wiki.aaps.app",
            LogoUri = "/logos/aaps.png",
            RedirectUris = ["info.nightscout.androidaps://oauth/callback"],
            TypicalScopes =
            [
                Scope.GlucoseReadWrite,
                Scope.TreatmentsReadWrite,
                Scope.TherapyReadWrite,
                Scope.DevicesReadWrite,
                Scope.FoodReadWrite,
            ],
        },
        new()
        {
            // One id for both apps: the Android applicationId and the iOS bundle id's base (a
            // build may add a suffix to the bundle id). No public homepage or logo yet.
            SoftwareId = "app.rockit.aid",
            DisplayName = "Rockit",
            RedirectUris = ["app.rockit.aid://oauth/callback"],
            TypicalScopes =
            [
                Scope.GlucoseReadWrite,
                Scope.TreatmentsReadWrite,
                Scope.DevicesReadWrite,
            ],
        },
        new()
        {
            // The classic self-hosted Nightscout server (cgm-remote-monitor) acting as a
            // read-only follower of a Nocturne tenant. "Nightscout" is the server, not a
            // distinct client app, so the id is rooted on the cgm-remote-monitor repo.
            SoftwareId = "org.nightscout.cgm-remote-monitor",
            DisplayName = "Nightscout (server)",
            Homepage = "https://nightscout.github.io/",
            LogoUri = "/logos/nightscout.png",
            RedirectUris = [],
            TypicalScopes =
            [
                Scope.GlucoseRead,
                Scope.TreatmentsRead,
                Scope.DevicesRead,
                Scope.TherapyRead,
            ],
        },
        new()
        {
            // Real Android applicationId (Sugarmate is now a Tandem Diabetes Care app).
            SoftwareId = "com.tandemdiabetes.sugarmate",
            DisplayName = "Sugarmate",
            Homepage = "https://sugarmate.io/",
            LogoUri = "/logos/sugarmate.png",
            RedirectUris = [],
            TypicalScopes = [Scope.GlucoseRead],
        },
        new()
        {
            // The maintained "Nightwatch" Android app (Markus Kallander); real package id.
            SoftwareId = "se.cornixit.nightwatch",
            DisplayName = "Nightwatch",
            Homepage = "https://play.google.com/store/apps/details?id=se.cornixit.nightwatch",
            RedirectUris = [],
            TypicalScopes = [Scope.GlucoseRead, Scope.TreatmentsRead],
        },
        new()
        {
            SoftwareId = "com.nocturne.follower",
            DisplayName = "Nocturne Follower",
            LogoUri = "/logos/nocturne.png",
            RedirectUris = [],
            TypicalScopes =
            [
                Scope.GlucoseRead,
                Scope.TreatmentsRead,
                Scope.DevicesRead,
                Scope.TherapyRead,
            ],
        },
        new()
        {
            SoftwareId = PreludeSoftwareId,
            DisplayName = "Prelude",
            Homepage = "https://github.com/nightscout/prelude",
            LogoUri = "/logos/prelude.svg",
            RedirectUris = ["dev.nocturne.prelude://oauth/callback"],
            TypicalScopes =
            [
                Scope.GlucoseRead,
                Scope.TreatmentsRead,
                Scope.DevicesRead,
            ],
        },
        new()
        {
            // The Pebble watchface's phone-side PebbleKit JS (src/Pebble). It signs in with the
            // device flow, so it has no redirect URI. It asks for the write scopes and the alerts only
            // when the person turns those parts on.
            SoftwareId = "dev.nocturne.pebble",
            DisplayName = "Nocturne for Pebble",
            Homepage = "https://github.com/nightscout/nocturne",
            LogoUri = "/logos/nocturne.png",
            RedirectUris = [],
            TypicalScopes =
            [
                Scope.GlucoseRead,
                Scope.TreatmentsRead,
                Scope.HeartRateReadWrite,
                Scope.StepCountReadWrite,
                Scope.AlertsRead,
            ],
        },
        new()
        {
            SoftwareId = "com.nocturne.widget.windows",
            DisplayName = "Nocturne Windows Widget",
            Homepage = "https://github.com/nightscout/nocturne",
            LogoUri = "/logos/nocturne.png",
            RedirectUris = ["com.nocturne.widget.windows://oauth/callback"],
            TypicalScopes =
            [
                Scope.GlucoseRead,
                Scope.TreatmentsRead,
                Scope.DevicesRead,
                Scope.TherapyRead,
                Scope.AlertsRead,
            ],
        },
        new()
        {
            SoftwareId = "com.nocturne.tray",
            DisplayName = "Nocturne Tray",
            Homepage = "https://github.com/nightscout/nocturne",
            LogoUri = "/logos/nocturne.png",
            // Auth-code + PKCE via a loopback listener (RFC 8252). The port varies per
            // login; loopback redirect matching is port-agnostic at authorize time.
            RedirectUris = ["http://127.0.0.1/callback"],
            TypicalScopes =
            [
                Scope.GlucoseRead,
                Scope.TreatmentsRead,
                Scope.DevicesRead,
                Scope.TherapyRead,
            ],
        },
        new()
        {
            // The browser extension (src/Web/packages/browser-extension) signs in with the device
            // flow, so it registers with no redirect URIs.
            SoftwareId = "com.nocturne.extension.chrome",
            DisplayName = "Nocturne for Chrome",
            Homepage = "https://getnocturne.dev/docs/browser-extension",
            LogoUri = "/logos/nocturne.png",
            RedirectUris = [],
            TypicalScopes =
            [
                Scope.GlucoseRead,
                Scope.TreatmentsRead,
                Scope.AlertsRead,
                Scope.DeviceNotify,
            ],
        },
        new()
        {
            // The browser extension (src/Web/packages/browser-extension) signs in with the device
            // flow, so it registers with no redirect URIs.
            SoftwareId = "com.nocturne.extension.firefox",
            DisplayName = "Nocturne for Firefox",
            Homepage = "https://getnocturne.dev/docs/browser-extension",
            LogoUri = "/logos/nocturne.png",
            RedirectUris = [],
            TypicalScopes =
            [
                Scope.GlucoseRead,
                Scope.TreatmentsRead,
                Scope.AlertsRead,
                Scope.DeviceNotify,
            ],
        },
        new()
        {
            // The TV app signs in with the device flow, so it registers with no redirect URIs. It asks for
            // alerts.readwrite as well when the person pairing it lets the TV acknowledge.
            SoftwareId = "com.nocturne.tv",
            DisplayName = "Nocturne for TV",
            Homepage = "https://getnocturne.dev",
            LogoUri = "/logos/nocturne.png",
            RedirectUris = [],
            TypicalScopes =
            [
                Scope.GlucoseRead,
                Scope.TreatmentsRead,
                Scope.DevicesRead,
                Scope.TherapyRead,
                Scope.AlertsRead,
                Scope.DeviceNotify,
            ],
        },
        new()
        {
            SoftwareId = "io.home-assistant.nocturne",
            DisplayName = "Home Assistant",
            Homepage = "https://www.home-assistant.io/",
            LogoUri = "/logos/home-assistant.png",
            RedirectUris = [],
            TypicalScopes =
            [
                Scope.GlucoseReadWrite,
                Scope.TreatmentsReadWrite,
                Scope.DevicesRead,
                Scope.TherapyRead,
                Scope.HeartRateReadWrite,
                Scope.StepCountReadWrite,
                // The alerts of its hub (/hubs/home-assistant), and the acknowledgement of one. The
                // member behind the grant decides whether that is for everyone or a mute of their own.
                Scope.AlertsRead,
                Scope.DeviceNotify,
            ],
        },
    };

    /// <summary>The Prelude Android app, which evaluates alert rules itself.</summary>
    public const string PreludeSoftwareId = "dev.nocturne.prelude";

    /// <summary>
    /// The well-known software_id used for follower (user-to-user sharing) grants.
    /// </summary>
    public const string FollowerSoftwareId = "com.nocturne.follower";

    /// <summary>
    /// Legacy constant kept for backward compatibility with existing follower grant code.
    /// </summary>
    public const string FollowerClientId = "nocturne-follower-internal";

    /// <summary>
    /// Look up a known app entry by its RFC 7591 software_id (reverse-DNS).
    /// </summary>
    /// <param name="softwareId">The reverse-DNS software_id to look up (e.g., <c>org.trio.diabetes</c>).</param>
    /// <returns>The matching <see cref="KnownClientEntry"/>, or <c>null</c> if not found.</returns>
    public static KnownClientEntry? MatchBySoftwareId(string softwareId) =>
        Entries.FirstOrDefault(e => string.Equals(e.SoftwareId, softwareId, StringComparison.Ordinal));

    /// <summary>
    /// How far a client <paramref name="isKnown"/> to the directory is the app its <paramref name="softwareId"/> names.
    /// </summary>
    public static OAuthClientIdentity IdentityOf(bool isKnown, string? softwareId, bool approvedByDeviceCode) =>
        !isKnown ? OAuthClientIdentity.SelfRegistered
        : approvedByDeviceCode ? OAuthClientIdentity.Unverified
        : softwareId is { } id && MatchBySoftwareId(id) is { IsWebApp: true } ? OAuthClientIdentity.Verified
        : OAuthClientIdentity.Claimed;

    /// <summary>
    /// The identity a client is shown with. A verified client takes its name, homepage and logo from
    /// its entry, so a stored copy from before the directory changed never reaches a reader; any other
    /// client keeps what it stored. The repositories call it for every client they read from a stored row.
    /// </summary>
    public static PresentedClientIdentity Present(
        bool isKnown,
        string? softwareId,
        string? displayName,
        string? clientName,
        string? clientUri,
        string? logoUri) =>
        isKnown && softwareId is { } id && MatchBySoftwareId(id) is { } entry
            ? new PresentedClientIdentity(entry.DisplayName, entry.DisplayName, entry.Homepage, entry.LogoUri)
            : isKnown
                ? new PresentedClientIdentity(displayName, clientName, clientUri, logoUri)
                : new PresentedClientIdentity(displayName, clientName, WebAddress(clientUri), WebAddress(logoUri));

    /// <summary><paramref name="address"/> when it is an absolute http or https address without user info, else null.</summary>
    public static string? WebAddress(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.UserInfo.Length == 0
            ? address
            : null;
}

/// <summary>The name, homepage and logo a client is shown with.</summary>
/// <seealso cref="KnownOAuthClients.Present"/>
public readonly record struct PresentedClientIdentity(
    string? DisplayName, string? ClientName, string? ClientUri, string? LogoUri);

/// <summary>
/// Entry in the known OAuth client directory.
/// </summary>
/// <seealso cref="KnownOAuthClients"/>
/// <seealso cref="Scope"/>
public class KnownClientEntry
{
    /// <summary>
    /// RFC 7591 software_id — reverse-DNS identifier stable across installs
    /// (e.g., "org.trio.diabetes").
    /// </summary>
    public string SoftwareId { get; set; } = string.Empty;

    /// <summary>
    /// Human-readable app name for the consent screen.
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// App homepage URL.
    /// </summary>
    public string? Homepage { get; set; }

    /// <summary>
    /// App logo URI for the consent screen.
    /// </summary>
    public string? LogoUri { get; set; }

    /// <summary>
    /// The only redirect URIs a dynamic registration may submit and still receive this identity.
    /// Empty means only a registration with no redirect URIs (device flow) is verified; an app with
    /// a per-install callback registers unverified.
    /// </summary>
    public List<string> RedirectUris { get; set; } = [];

    /// <summary>
    /// Whether every redirect URI is an https address, which only the holder of its domain answers. Any app on a
    /// device can register the scheme of another one or listen on its loopback port.
    /// </summary>
    public bool IsWebApp =>
        RedirectUris.Count > 0
        && RedirectUris.TrueForAll(uri => uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The scopes the app needs for what it reads and writes. The key guide and the tests read them;
    /// a grant never does: it holds what the app asks for and the person approves, so a change here
    /// reaches no grant.
    /// </summary>
    public List<string> TypicalScopes { get; set; } = [];
}
