using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services.ResponseCapture;

/// <summary>
/// A client registered through <c>ConfigureConnectorClient</c> alone, with nothing else in the
/// container, captures an armed sync's responses into the store the container holds.
/// </summary>
public class ConnectorClientCaptureTests
{
    [Fact]
    public async Task A_connector_client_captures_into_the_containers_store()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient("probe")
            .ConfigureConnectorClient(baseUrl: null)
            .ConfigurePrimaryHttpMessageHandler(() => new Upstream());
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<ConnectorResponseCaptureStore>();
        var tenant = Guid.NewGuid();
        store.Arm(tenant, "clientprobe", 1, provider.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(1));

        using (ConnectorCall.Enter(tenant, new ProbeConfiguration()))
        {
            await provider.GetRequiredService<IHttpClientFactory>().CreateClient("probe")
                .GetStringAsync("http://127.0.0.1/data");
        }

        store.List(tenant, "clientprobe").Should().ContainSingle().Which.Url.Should().Be("http://127.0.0.1/data");
    }

    [ConnectorRegistration("ClientProbe", "probe-service", "PROBE", "ConnectSource.Nightscout", Manufacturer = null, Relay = false)]
    private sealed class ProbeConfiguration : BaseConnectorConfiguration;

    private sealed class Upstream : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"sg\":100}", Encoding.UTF8, "application/json"),
            });
    }
}
