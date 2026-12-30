using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Models.Connectors;
using GlookoUserData = Nocturne.Connectors.Glooko.Services.GlookoUserData;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>A Glooko session that is signed in, with a patient code, or one whose every sign-in Glooko refuses.</summary>
public sealed class SignedInGlookoTokenProvider(TimeProvider? clock = null, bool refuses = false) : GlookoAuthTokenProvider(
    new HttpClient(), new ConnectorTokenCache(clock ?? TimeProvider.System),
    new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null), ResolvedTenant.Accessor(),
    NullLogger<GlookoAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), clock ?? TimeProvider.System)
{
    protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
        GlookoConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        if (refuses)
        {
            RecordSignInRefused(ConnectorSyncReason.SignInCredentialsRefused);
            return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>((null, now, null));
        }

        return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>((
            "session", now.AddHours(1),
            new Dictionary<string, string>
            {
                ["UserData"] = JsonSerializer.Serialize(
                    new GlookoUserData { User = new GlookoUserLogin { GlookoCode = "eu-test-code" } }),
            }));
    }
}
