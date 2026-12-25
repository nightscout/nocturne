using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>An Apple provider whose signing key the test holds, and the notifications Apple would sign with it.</summary>
internal sealed class AppleNotices
{
    public const string Issuer = "https://appleid.apple.com";
    public const string ServicesId = "run.nocturne.signin";
    public const string PrimaryAppId = "run.nocturne.app";
    public const string AppleSub = "001234.apple-user";

    public RsaSecurityKey Key { get; } = new(RSA.Create(2048)) { KeyId = "apple-key" };
    public Mock<IOidcProviderService> Providers { get; } = new();
    public Mock<IOidcConfigurationSource> Configurations { get; } = new();

    public AppleNotices(Guid providerId)
    {
        Providers.Setup(p => p.GetEnabledProvidersAsync()).ReturnsAsync(
        [
            new OidcProvider { Id = Guid.NewGuid(), ProviderType = OidcProviderType.Oidc, IssuerUrl = "https://other", ClientId = "x" },
            new OidcProvider
            {
                Id = providerId,
                ProviderType = OidcProviderType.Apple,
                IssuerUrl = Issuer,
                ClientId = ServicesId,
                Apple = new AppleProviderSettings { PrimaryAppId = PrimaryAppId },
            },
        ]);

        var configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
        configuration.SigningKeys.Add(Key);
        Configurations.Setup(c => c.GetAsync(Issuer, It.IsAny<CancellationToken>())).ReturnsAsync(configuration);
    }

    public AppleNotificationService Service(
        ISubjectRepository subjects, IRefreshTokenService sessions, IAuthAuditService audit) =>
        new(Providers.Object, Configurations.Object, subjects, sessions, audit, NullLogger<AppleNotificationService>.Instance);

    public string Notification(
        string type, string? email = null, string audience = ServicesId, SecurityKey? key = null,
        bool eventsAsString = true, string sub = AppleSub, DateTime? expires = null, DateTime? issuedAt = null)
    {
        var events = new Dictionary<string, object> { ["type"] = type, ["sub"] = sub, ["event_time"] = 1700000000000 };
        if (email is not null)
            events["email"] = email;

        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            IssuedAt = issuedAt ?? (expires is null ? DateTime.UtcNow : expires.Value.AddMinutes(-5)),
            Expires = expires,
            Claims = new Dictionary<string, object>
            {
                ["jti"] = Guid.NewGuid().ToString(),
                ["events"] = eventsAsString ? JsonSerializer.Serialize(events) : events,
            },
            SigningCredentials = new SigningCredentials(key ?? Key, SecurityAlgorithms.RsaSha256),
        });
    }
}
