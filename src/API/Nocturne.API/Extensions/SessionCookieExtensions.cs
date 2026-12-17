using System.Net;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Configuration;
using ConfigSameSiteMode = Nocturne.Core.Models.Configuration.SameSiteMode;

namespace Nocturne.API.Extensions;

/// <summary>
/// Shared cookie-writing logic for the auth cookies: the session token pairs issued by any auth
/// flow, the OIDC state cookies, and the <c>Domain</c> attributes all of them are written with.
/// </summary>
public static class SessionCookieExtensions
{
    /// <summary>
    /// The non-HttpOnly flag cookie the frontend reads to know a session exists.
    /// </summary>
    public const string IsAuthenticatedCookieName = "IsAuthenticated";

    /// <summary>
    /// The non-HttpOnly preference cookie naming the method that last completed a sign-in, so the
    /// login form can lead with it instead of a fixed order. Written by
    /// <see cref="SetLastSignInCookie"/>; the web app only reads it.
    /// </summary>
    public const string LastSignInCookieName = "LastSignIn";

    /// <summary>
    /// The HttpOnly cookie that carries a TOTP step-up token from the OIDC callback, a browser
    /// redirect, to the web app's login page, which reads it once to open the authenticator step.
    /// Written by <see cref="SetTotpStepUpCookie"/>; the web app deletes it on read.
    /// </summary>
    public const string TotpStepUpCookieName = ".Nocturne.TotpStepUp";

    /// <summary>
    /// The HttpOnly cookie holding the token of a device its holder trusted at the authenticator
    /// step. It is no credential on its own: <see cref="ITrustedDeviceService"/> honours it only
    /// after a primary factor has passed for the subject it was minted for. Sign-out leaves it,
    /// since coming back without the code is what it is for.
    /// </summary>
    public const string TrustedDeviceCookieName = ".Nocturne.TrustedDevice";

    /// <summary>
    /// The HttpOnly cookie holding the token of a provider identity offered to an existing account
    /// (<see cref="PendingIdentityLinkService"/>). Written by the OIDC callback, read and deleted by
    /// the next sign-in to complete on the same host, which adds the identity when that sign-in was
    /// the offered account's.
    /// </summary>
    public const string PendingIdentityLinkCookieName = ".Nocturne.PendingIdentityLink";

    /// <summary>
    /// The HttpOnly cookie naming the identity provider a sign-in just added, so the web app can say
    /// so once. Written by <see cref="SetIdentityLinkedCookie"/>; the web app deletes it on read.
    /// </summary>
    public const string IdentityLinkedCookieName = ".Nocturne.IdentityLinked";

    /// <summary>How long the web app has to show that an identity was added.</summary>
    private static readonly TimeSpan IdentityLinkedLifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The sign-in methods <see cref="LastSignInCookieName"/> can name. The web app's
    /// <c>last-sign-in.ts</c> parses these same values.
    /// </summary>
    public static class SignInMethods
    {
        public const string Passkey = "passkey";
        public const string Oidc = "oidc";
    }

    /// <summary>
    /// How long the sign-in hint outlives the sign-in that wrote it. It is the memory a
    /// signed-out visitor comes back to, so it has to survive far longer than any session.
    /// </summary>
    private static readonly TimeSpan LastSignInLifetime = TimeSpan.FromDays(365);

    /// <summary>
    /// Derive the session-cookie <c>Domain</c> attribute from the configured base domain, so a
    /// session established on one tenant subdomain is carried to the apex dashboard and to sibling
    /// tenants the subject belongs to. Returns null (host-only cookies) when widening is unsafe.
    /// </summary>
    /// <remarks>
    /// Three cases yield null. A single-label host ("localhost") cannot carry a Domain attribute at
    /// all — browsers reject it. Chromium does not reliably scope cookies across
    /// <c>*.localhost</c> names, so local development keeps host-only cookies rather than silently
    /// dropping every session cookie; dev works per-host as it always has. And an IP literal has no
    /// domain hierarchy to widen into — a browser discards any cookie whose Domain attribute is set
    /// on an IP host, so a LAN install reached at <c>192.168.1.10:1612</c> would be unable to hold a
    /// session at all.
    /// </remarks>
    public static string? ResolveCookieDomain(string? baseDomain)
    {
        // A Domain attribute is a bare hostname: it carries no port, and a value with one is
        // discarded wholesale by the browser (taking the session with it).
        var (host, _) = BaseDomainOptions.SplitHostPort(baseDomain ?? "");
        if (string.IsNullOrEmpty(host))
            return null;

        // Covers IPv4 ("192.168.1.10", which contains dots and would otherwise widen) and bare
        // IPv6. A bracketed IPv6 literal fails to parse here but is caught by the dot check below.
        if (IPAddress.TryParse(host, out _))
            return null;

        if (!host.Contains('.'))
            return null;

        if (host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return null;

        return $".{host}";
    }

    /// <summary>
    /// Fill in the cookie <c>Domain</c> attributes, all three of which are derived from the base
    /// domain rather than configured. Applied as a post-configure so explicit configuration
    /// still wins.
    /// </summary>
    /// <remarks>
    /// <see cref="CookieSettings.Domain"/> is defaulted before <see cref="CookieSettings.StateDomain"/>
    /// reads it, so an operator override moves both together while the derived value reaches both
    /// as well.
    /// </remarks>
    public static void ApplyCookieDomainDefaults(OidcOptions options, string? baseDomain)
    {
        options.Cookie.SessionDomain ??= ResolveCookieDomain(baseDomain);
        options.Cookie.Domain ??= ResolveCookieDomain(baseDomain);
        options.Cookie.StateDomain ??= options.Cookie.Domain;
    }

    /// <summary>
    /// Append access-token, refresh-token, and IsAuthenticated cookies to the response,
    /// using the centralized <see cref="OidcOptions"/> configuration for names, domain,
    /// path, security flags, and refresh-token lifetime.
    /// </summary>
    public static void SetSessionCookies(
        this HttpResponse response, SessionTokenPair session, OidcOptions options) =>
        response.SetSessionCookies(
            session.AccessToken,
            session.RefreshToken,
            DateTimeOffset.UtcNow.AddSeconds(session.ExpiresInSeconds),
            options);

    /// <summary>
    /// The single session-cookie writer. Every auth flow (OIDC callback, passkey, TOTP, setup,
    /// demo, dev, and the silent refresh in <c>SessionCookieHandler</c>) funnels through here so
    /// the cookie attributes — above all <c>Domain</c> — cannot drift between them.
    /// </summary>
    public static void SetSessionCookies(
        this HttpResponse response,
        string accessToken,
        string refreshToken,
        DateTimeOffset accessTokenExpiresAt,
        OidcOptions options)
    {
        var sameSite = MapSameSiteMode(options.Cookie.SameSite);
        var refreshExpiresAt = DateTimeOffset.UtcNow.Add(options.Session.RefreshTokenLifetime);

        // Order matters: Response.Cookies.Delete strips already-appended Set-Cookie headers that
        // match by path, so deleting after appending would cancel the write we just made.
        ExpireHostScopedSessionCookies(response, options);

        response.Cookies.Append(options.Cookie.AccessTokenName, accessToken, new CookieOptions
        {
            HttpOnly = options.Cookie.HttpOnly,
            Secure = options.Cookie.Secure,
            SameSite = sameSite,
            Path = options.Cookie.Path,
            Domain = options.Cookie.SessionDomain,
            IsEssential = true,
            Expires = accessTokenExpiresAt,
        });

        response.Cookies.Append(options.Cookie.RefreshTokenName, refreshToken, new CookieOptions
        {
            HttpOnly = true, // Always HttpOnly for refresh tokens
            Secure = options.Cookie.Secure,
            SameSite = sameSite,
            Path = options.Cookie.Path,
            Domain = options.Cookie.SessionDomain,
            IsEssential = true,
            Expires = refreshExpiresAt,
        });

        response.Cookies.Append(IsAuthenticatedCookieName, "true", new CookieOptions
        {
            HttpOnly = false,
            Secure = options.Cookie.Secure,
            SameSite = sameSite,
            Path = options.Cookie.Path,
            Domain = options.Cookie.SessionDomain,
            Expires = refreshExpiresAt,
        });
    }

    /// <summary>
    /// Record which method just completed a sign-in, so the login form can lead with it next time.
    /// Written at the same <c>Domain</c> as the session cookies, so one answer serves a tenant
    /// subdomain, its siblings and the apex alike.
    /// </summary>
    /// <remarks>
    /// <paramref name="method"/> is one of <see cref="SignInMethods"/>; <paramref name="providerId"/>
    /// names the identity provider for <see cref="SignInMethods.Oidc"/>.
    /// <para>
    /// Not folded into <see cref="SetSessionCookies(HttpResponse, string, string, DateTimeOffset, OidcOptions)"/>:
    /// a silent token refresh writes session cookies too and knows nothing about how the session
    /// began, so it would overwrite the hint with a guess. Deliberately not cleared on sign-out.
    /// </para>
    /// </remarks>
    public static void SetLastSignInCookie(
        this HttpResponse response, string method, string? providerId, OidcOptions options)
    {
        response.Cookies.Append(
            LastSignInCookieName,
            string.IsNullOrEmpty(providerId) ? method : $"{method}:{providerId}",
            new CookieOptions
            {
                HttpOnly = false,
                Secure = options.Cookie.Secure,
                SameSite = MapSameSiteMode(options.Cookie.SameSite),
                Path = options.Cookie.Path,
                Domain = options.Cookie.SessionDomain,
                IsEssential = true,
                Expires = DateTimeOffset.UtcNow.Add(LastSignInLifetime),
            });
    }

    /// <summary>
    /// Hand a step-up token to the login page across a redirect. Host-only: the token is redeemed
    /// on the host the callback ran on, so no other host needs it. Path is fixed at the root
    /// because the web app, which deletes it, cannot read <see cref="CookieSettings.Path"/>.
    /// </summary>
    public static void SetTotpStepUpCookie(
        this HttpResponse response, string stepUpToken, OidcOptions options)
    {
        response.Cookies.Append(TotpStepUpCookieName, stepUpToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = options.Cookie.Secure,
            SameSite = MapSameSiteMode(options.Cookie.SameSite),
            Path = "/",
            IsEssential = true,
            MaxAge = TotpService.StepUpExpiry,
        });
    }

    /// <summary>
    /// Hand the token of an identity offer to the sign-in that completes it. Host-only, like
    /// <see cref="SetTotpStepUpCookie"/>: the offer is bound to the host it was made on. Path is
    /// fixed at the root because the web app forwards and deletes it.
    /// </summary>
    public static void SetPendingIdentityLinkCookie(
        this HttpResponse response, string token, DateTime expiresAt, OidcOptions options)
    {
        response.Cookies.Append(PendingIdentityLinkCookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = options.Cookie.Secure,
            SameSite = MapSameSiteMode(options.Cookie.SameSite),
            Path = "/",
            IsEssential = true,
            Expires = new DateTimeOffset(DateTime.SpecifyKind(expiresAt, DateTimeKind.Utc)),
        });
    }

    /// <summary>Delete the identity offer cookie, mirroring <see cref="SetPendingIdentityLinkCookie"/>.</summary>
    public static void ClearPendingIdentityLinkCookie(this HttpResponse response) =>
        response.Cookies.Delete(PendingIdentityLinkCookieName, new CookieOptions { Path = "/" });

    /// <summary>
    /// Tell the web app, once, which identity provider the sign-in just added. Host-only and at the
    /// root, like <see cref="SetTotpStepUpCookie"/>.
    /// </summary>
    public static void SetIdentityLinkedCookie(this HttpResponse response, string providerName, OidcOptions options)
    {
        response.Cookies.Append(IdentityLinkedCookieName, providerName, new CookieOptions
        {
            HttpOnly = true,
            Secure = options.Cookie.Secure,
            SameSite = MapSameSiteMode(options.Cookie.SameSite),
            Path = "/",
            IsEssential = true,
            MaxAge = IdentityLinkedLifetime,
        });
    }

    /// <summary>
    /// Give the browser the token of the device it was just trusted as. Written at the session
    /// cookies' <c>Domain</c>, because the trust belongs to the subject and so serves every tenant
    /// host the session does.
    /// </summary>
    public static void SetTrustedDeviceCookie(
        this HttpResponse response, TrustedDeviceGrant grant, OidcOptions options)
    {
        response.Cookies.Append(TrustedDeviceCookieName, grant.Token, new CookieOptions
        {
            HttpOnly = true,
            Secure = options.Cookie.Secure,
            SameSite = MapSameSiteMode(options.Cookie.SameSite),
            Path = options.Cookie.Path,
            Domain = options.Cookie.SessionDomain,
            IsEssential = true,
            Expires = new DateTimeOffset(DateTime.SpecifyKind(grant.ExpiresAt, DateTimeKind.Utc)),
        });
    }

    /// <summary>
    /// Delete the trusted-device cookie, mirroring <see cref="SetTrustedDeviceCookie"/>.
    /// </summary>
    public static void ClearTrustedDeviceCookie(this HttpResponse response, OidcOptions options)
    {
        response.Cookies.Delete(TrustedDeviceCookieName, new CookieOptions
        {
            Path = options.Cookie.Path,
            Domain = options.Cookie.SessionDomain,
        });
    }

    /// <summary>
    /// Delete the session cookies, mirroring <see cref="SetSessionCookies(HttpResponse, string, string, DateTimeOffset, OidcOptions)"/>.
    /// A cookie is keyed by name, domain, and path, so sign-out must present the same
    /// <c>Domain</c> the write used or the browser keeps the session cookie.
    /// </summary>
    public static void ClearSessionCookies(this HttpResponse response, OidcOptions options)
    {
        // Order matters: Response.Cookies.Delete strips already-appended Set-Cookie headers that
        // match by path, so deleting after appending would cancel the deletes below.
        ExpireHostScopedSessionCookies(response, options);

        var cookieOptions = new CookieOptions
        {
            Path = options.Cookie.Path,
            Domain = options.Cookie.SessionDomain,
        };

        response.Cookies.Delete(options.Cookie.AccessTokenName, cookieOptions);
        response.Cookies.Delete(options.Cookie.RefreshTokenName, cookieOptions);
        response.Cookies.Delete(IsAuthenticatedCookieName, cookieOptions);
    }

    /// <summary>
    /// Expire the host-only variants of the session cookies, i.e. the same names written without a
    /// <c>Domain</c> attribute. No-op when cookies are already host-scoped, which would otherwise
    /// emit an expiry for the very cookie being written.
    /// </summary>
    /// <remarks>
    /// A client that authenticated before the domain was widened holds both variants, and the
    /// browser sends both under one <c>Cookie</c> header with no way for the server to tell them
    /// apart, so whichever the server reads is arbitrary. Clearing the narrow variant alongside
    /// every write makes every client converge on the domain-wide cookie after a single
    /// authenticated response; doing it on sign-out too stops the stale narrow cookie surviving
    /// and re-authenticating the "signed-out" browser.
    /// </remarks>
    private static void ExpireHostScopedSessionCookies(HttpResponse response, OidcOptions options)
    {
        if (string.IsNullOrEmpty(options.Cookie.SessionDomain))
            return;

        var hostScoped = new CookieOptions { Path = options.Cookie.Path };

        response.Cookies.Delete(options.Cookie.AccessTokenName, hostScoped);
        response.Cookies.Delete(options.Cookie.RefreshTokenName, hostScoped);
        response.Cookies.Delete(IsAuthenticatedCookieName, hostScoped);
    }

    /// <summary>
    /// The single OIDC state-cookie writer, shared by the login, account-link, and setup flows so
    /// their <c>Domain</c> cannot drift — the setup flow reuses the login flow's cookie name, and
    /// two same-named cookies at different scopes are indistinguishable in the request header.
    /// </summary>
    public static void SetStateCookie(
        this HttpResponse response,
        string name,
        string state,
        DateTimeOffset expiresAt,
        OidcOptions options)
    {
        // Order matters: Response.Cookies.Delete strips already-appended Set-Cookie headers that
        // match by path, so deleting after appending would cancel the write we just made.
        ExpireHostScopedStateCookie(response, name, options);

        response.Cookies.Append(name, state, new CookieOptions
        {
            HttpOnly = true,
            Secure = options.Cookie.Secure,
            SameSite = MapSameSiteMode(options.Cookie.SameSite),
            Path = options.Cookie.Path,
            Domain = options.Cookie.StateDomain,
            Expires = expiresAt,
        });
    }

    /// <summary>
    /// Delete an OIDC state cookie, mirroring <see cref="SetStateCookie"/>. State is single-use,
    /// so this runs on every callback, successful or not.
    /// </summary>
    public static void ClearStateCookie(this HttpResponse response, string name, OidcOptions options)
    {
        ExpireHostScopedStateCookie(response, name, options);

        response.Cookies.Delete(name, new CookieOptions
        {
            Path = options.Cookie.Path,
            Domain = options.Cookie.StateDomain,
        });
    }

    /// <summary>
    /// The state-cookie counterpart of <see cref="ExpireHostScopedSessionCookies"/>: a browser
    /// holding a pre-widening host-only cookie of this name sends both, and a stale one shadowing
    /// the fresh one costs a login attempt.
    /// </summary>
    private static void ExpireHostScopedStateCookie(
        HttpResponse response, string name, OidcOptions options)
    {
        if (string.IsNullOrEmpty(options.Cookie.StateDomain))
            return;

        response.Cookies.Delete(name, new CookieOptions { Path = options.Cookie.Path });
    }

    internal static Microsoft.AspNetCore.Http.SameSiteMode MapSameSiteMode(
        ConfigSameSiteMode mode) => mode switch
    {
        ConfigSameSiteMode.None => Microsoft.AspNetCore.Http.SameSiteMode.None,
        ConfigSameSiteMode.Lax => Microsoft.AspNetCore.Http.SameSiteMode.Lax,
        ConfigSameSiteMode.Strict => Microsoft.AspNetCore.Http.SameSiteMode.Strict,
        _ => Microsoft.AspNetCore.Http.SameSiteMode.Lax,
    };
}
