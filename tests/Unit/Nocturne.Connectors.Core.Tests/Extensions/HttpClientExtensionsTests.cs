using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Infrastructure.Outbound;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Extensions;

public class HttpClientExtensionsTests
{
    [Fact]
    public void EveryConnectorClient_SharesOneGuardLookupCache()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient("first").ConfigureConnectorClient(null);
        services.AddHttpClient("second").ConfigureConnectorClient(null);
        using var provider = services.BuildServiceProvider();

        var first = provider.GetRequiredService<CachedAddressResolver>();
        var second = provider.GetRequiredService<CachedAddressResolver>();

        second.Should().BeSameAs(first, "the cache only saves lookups if every client reads the same one");
        provider.GetRequiredService<LinkLocalGuardHandler>().Should().NotBeNull();
    }
}
