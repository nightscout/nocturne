using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// Operator-defined OIDC provider configuration from appsettings.json.
/// When one or more providers are defined in <c>Oidc:Providers[]</c>, the database
/// is bypassed entirely and the management UI is hidden.
/// </summary>
/// <remarks>
/// <see cref="ClientSecret"/> should be supplied via environment variables or a secrets manager,
/// not committed to appsettings.json.
/// </remarks>
/// <seealso cref="OidcOptions"/>
/// <seealso cref="Nocturne.Core.Models.Authorization.OidcProvider"/>
public class OidcProviderConfig
{
    /// <summary>Display name for this provider (shown on the login screen).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Authentication protocol. Defaults to <see cref="OidcProviderType.Oidc"/>; set to
    /// <see cref="OidcProviderType.OAuth2"/> for a plain OAuth2 provider, supplying <see cref="OAuth2"/>.
    /// </summary>
    public OidcProviderType ProviderType { get; set; } = OidcProviderType.Oidc;

    /// <summary>
    /// Endpoint and claim configuration for a plain OAuth2 provider. Required when
    /// <see cref="ProviderType"/> is <see cref="OidcProviderType.OAuth2"/>.
    /// </summary>
    public OAuth2ProviderSettings? OAuth2 { get; set; }

    /// <summary>
    /// Team and key IDs for Sign in with Apple. Required when <see cref="ProviderType"/> is
    /// <see cref="OidcProviderType.Apple"/>; <see cref="ClientSecret"/> then holds the <c>.p8</c> key.
    /// </summary>
    public AppleProviderSettings? Apple { get; set; }

    /// <summary>
    /// Issuer URL. OIDC discovery base; for OAuth2 the stable identity namespace (e.g. <c>https://github.com</c>).
    /// </summary>
    public string IssuerUrl { get; set; } = string.Empty;

    /// <summary>OAuth2 client ID registered with the provider.</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>OAuth2 client secret. Should be supplied via secrets manager, not checked into source.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>
    /// Scopes to request during authorization. Left empty by default: .NET configuration binding
    /// appends config-supplied scopes to whatever the list already contains, so a non-empty default
    /// would pollute every provider's scopes (e.g. an OAuth2 provider would get <c>openid</c> forced
    /// on). The provider service backfills protocol defaults from an empty list — OIDC providers get
    /// <c>openid profile email</c>, OAuth2 providers use exactly the scopes they configure.
    /// </summary>
    public List<string> Scopes { get; set; } = [];

    /// <summary>Default <see cref="Nocturne.Core.Models.Authorization.Role"/> names to assign to new users from this provider.</summary>
    public List<string> DefaultRoles { get; set; } = ["readable"];

    /// <summary>Whether this provider is enabled for login.</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// Whether this provider's verified email may find an existing account for an identity no
    /// account holds yet. Unset, it follows <see cref="OidcEmailTrust.IsTrustedByDefault"/>.
    /// </summary>
    public bool? TrustEmailForAccountMatching { get; set; }

    /// <summary>Display order in the login UI (lower numbers appear first).</summary>
    public int DisplayOrder { get; set; } = 0;

    /// <summary>
    /// Known slugs: "google", "apple", "microsoft", "github".
    /// Any other value is treated as a URL.
    /// </summary>
    public string? Icon { get; set; }

    /// <summary>Button background color for the login UI (CSS color value).</summary>
    public string? ButtonColor { get; set; }
}
