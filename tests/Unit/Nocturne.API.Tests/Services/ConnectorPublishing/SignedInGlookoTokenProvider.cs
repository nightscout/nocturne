using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Tests.Shared.Connectors;
using GlookoUserData = Nocturne.Connectors.Glooko.Services.GlookoUserData;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>A Glooko session that is signed in, with a patient code.</summary>
internal sealed class SignedInGlookoTokenProvider(TimeProvider? clock = null) : GlookoAuthTokenProvider(
    new HttpClient(), new ConnectorTokenCache(clock ?? TimeProvider.System),
    new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null), ResolvedTenant.Accessor(),
    NullLogger<GlookoAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), clock ?? TimeProvider.System)
{
    protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
        GlookoConnectorConfiguration config, CancellationToken cancellationToken) =>
        Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>((
            "session", (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime.AddHours(1),
            new Dictionary<string, string>
            {
                ["UserData"] = JsonSerializer.Serialize(
                    new GlookoUserData { User = new GlookoUserLogin { GlookoCode = "eu-test-code" } }),
            }));
}
