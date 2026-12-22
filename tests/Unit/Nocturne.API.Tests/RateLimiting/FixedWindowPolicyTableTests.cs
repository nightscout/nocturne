using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.API.Tests.RateLimiting;

/// <summary>
/// Pins <see cref="ServiceRegistrationExtensions.FixedWindowPolicies"/>: each policy's ceiling and window, and
/// the bucket three requests fall in. Two reach the API directly, one of them from a signed-in person, and one is
/// made for a person by the SvelteKit server behind the gateway.
/// </summary>
[Trait("Category", "Unit")]
public class FixedWindowPolicyTableTests
{
    private const string InstanceKey = "test-instance-key";
    private const string GatewayAddress = "10.0.1.7";
    private const string DirectAddress = "198.51.100.9";
    private const string PersonBehindTheProxy = "203.0.113.4";
    private const string SessionToken = "session-a";
    private const string Host = "Site.Example.com";
    private const string LoweredHost = "site.example.com";

    private static readonly Guid RouteId = Guid.Parse("0197c2a4-6d1e-7b3a-9f00-1a2b3c4d5e6f");
    private static readonly OidcOptions Oidc = new();

    private static readonly Buckets PerClient = new(DirectAddress, DirectAddress, PersonBehindTheProxy);
    private static readonly Buckets PerHost = new(LoweredHost, LoweredHost, LoweredHost);
    private static readonly Buckets PerClockFace = new(FaceBucket, FaceBucket, FaceBucket);
    private static readonly Buckets PerCredential = new(
        FaceBucket,
        $"{LoweredHost}|{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(SessionToken)))}",
        FaceBucket);

    private static string FaceBucket => $"{LoweredHost}|{RouteId:N}";

    /// <summary>The partition of a request with no signed-in person, with one, and behind the proxy.</summary>
    private sealed record Buckets(string Anonymous, string SignedIn, string BehindTheProxy);

    private static readonly (string Policy, int PermitLimit, TimeSpan Window, Buckets Buckets)[] Expected =
    [
        ("oauth-token", 30, TimeSpan.FromMinutes(1), PerClient),
        ("oauth-device", 10, TimeSpan.FromMinutes(1), PerClient),
        ("oauth-register", 10, TimeSpan.FromHours(1), PerClient),
        ("oauth-device-approve", 20, TimeSpan.FromMinutes(1), PerClient),
        ("totp-login", 10, TimeSpan.FromMinutes(1), PerClient),
        ("passkey-login", 30, TimeSpan.FromMinutes(1), PerClient),
        ("passkey-register", 20, TimeSpan.FromMinutes(1), PerClient),
        ("passkey-recovery", 10, TimeSpan.FromMinutes(10), PerClient),
        ("passkey-access-request", 5, TimeSpan.FromMinutes(10), PerClient),
        ("setup", 20, TimeSpan.FromMinutes(1), PerClient),
        ("name-availability", 60, TimeSpan.FromMinutes(1), PerClient),
        ("invite-lookup", 30, TimeSpan.FromMinutes(1), PerClient),
        ("guest-activate", 5, TimeSpan.FromMinutes(10), PerClient),
        ("login-handoff", 10, TimeSpan.FromMinutes(1), PerClient),
        ("recovery-link", 5, TimeSpan.FromMinutes(10), PerClient),
        ("email-confirmation", 5, TimeSpan.FromMinutes(10), PerClient),
        ("recovery-email", 5, TimeSpan.FromMinutes(10), PerClient),
        ("demo-session", 10, TimeSpan.FromMinutes(5), PerClient),
        ("support-issues", 5, TimeSpan.FromHours(1), PerClient),
        ("wrapped-public", 300, TimeSpan.FromMinutes(1), PerClient),
        ("contributions", 10, TimeSpan.FromHours(1), PerClient),
        ("connector-verify", 5, TimeSpan.FromMinutes(5), PerClient),
        ("docs", 30, TimeSpan.FromMinutes(1), PerClient),
        ("page-view", 120, TimeSpan.FromMinutes(1), PerClient),
        ("statistics-compute", 60, TimeSpan.FromMinutes(1), PerHost),
        ("no-account-alerts", 300, TimeSpan.FromMinutes(1), PerCredential),
        ("clock-face-data", 120, TimeSpan.FromMinutes(1), PerClockFace),
        ("clock-alert-actions", 30, TimeSpan.FromMinutes(1), PerClockFace),
    ];

    [Fact]
    public void EveryPolicy_HasItsCeilingAndWindow()
    {
        ServiceRegistrationExtensions.FixedWindowPolicies
            .Select(p => (p.Policy, p.PermitLimit, p.Window))
            .Should().BeEquivalentTo(Expected.Select(e => (e.Policy, e.PermitLimit, e.Window)));
    }

    [Fact]
    public async Task EveryPolicy_CountsARequestInItsBucket()
    {
        var anonymous = await RequestAsync(DirectAddress);
        var signedIn = await RequestAsync(DirectAddress, SignIn);
        var behindTheProxy = await RequestAsync(GatewayAddress, NameThePersonAsTheProxyDoes);
        var keys = ServiceRegistrationExtensions.RateLimitPartitionKeys();

        Expected
            .Select(e => (e.Policy, new Buckets(keys[e.Policy](anonymous), keys[e.Policy](signedIn), keys[e.Policy](behindTheProxy))))
            .Should().Equal(Expected.Select(e => (e.Policy, e.Buckets)));
    }

    /// <remarks>
    /// <see cref="ServiceRegistrationExtensions.CustomReportRunRateLimitPolicy"/> limits runs in flight and
    /// <see cref="ServiceRegistrationExtensions.TranslationDraftsRateLimitPolicy"/> slides its window.
    /// </remarks>
    [Fact]
    public void OnlyThePoliciesWithNoFixedWindow_AreOutsideTheTable()
    {
        ServiceRegistrationExtensions.RateLimitPartitionKeys().Keys
            .Except(ServiceRegistrationExtensions.FixedWindowPolicies.Select(p => p.Policy))
            .Should().BeEquivalentTo(
                ServiceRegistrationExtensions.CustomReportRunRateLimitPolicy,
                ServiceRegistrationExtensions.TranslationDraftsRateLimitPolicy);
    }

    /// <summary>A request as the limiter sees it: after <see cref="ClientAddressMiddleware"/> has settled the client's address.</summary>
    private static async Task<HttpContext> RequestAsync(string peerAddress, Action<HttpContext>? shape = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [ServiceNames.ConfigKeys.InstanceKey] = InstanceKey })
                .Build())
            .AddSingleton<IOptions<OidcOptions>>(new OptionsWrapper<OidcOptions>(Oidc))
            .AddSingleton<ClientAddressResolver>()
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Connection.RemoteIpAddress = IPAddress.Parse(peerAddress);
        context.Request.Host = new HostString(Host);
        context.Request.RouteValues["id"] = RouteId.ToString();
        shape?.Invoke(context);

        await new ClientAddressMiddleware(_ => Task.CompletedTask, services.GetRequiredService<ClientAddressResolver>())
            .InvokeAsync(context);
        return context;
    }

    private static void SignIn(HttpContext context)
    {
        context.Request.Headers.Cookie = $"{Oidc.Cookie.AccessTokenName}={SessionToken}";
        context.SetAuthContext(new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = Guid.CreateVersion7(),
        });
    }

    private static void NameThePersonAsTheProxyDoes(HttpContext context)
    {
        context.Request.Headers[ServiceNames.Headers.ClientIp] = PersonBehindTheProxy;
        context.Request.Headers[ServiceNames.Headers.ClientIpSignature] = Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(InstanceKey), Encoding.UTF8.GetBytes(PersonBehindTheProxy)));
    }
}
