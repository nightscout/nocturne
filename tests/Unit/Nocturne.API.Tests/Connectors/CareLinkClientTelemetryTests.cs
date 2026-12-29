using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.CareLink;
using Nocturne.Connectors.CareLink.Services;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Constants;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Connectors;

/// <summary>The address of a Guardian ends in the username of the person followed, which is in no log and no span.</summary>
[Trait("Category", "Unit")]
public class CareLinkClientTelemetryTests
{
    [Theory]
    [InlineData("/patient/m2m/connect/data/gc/patients/followed-person?msgType=last24hours", "/patient/m2m/connect/data/gc/patients/…")]
    [InlineData("/patient/users/me?a=followed-person", "/patient/users/me")]
    public async Task A_request_shows_nobody(string sent, string shown)
    {
        var capture = new ListLoggerProvider();
        var receiver = new Receiver();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        new CareLinkConnectorInstaller().Install(
            services,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Connectors:CareLink:Enabled"] = "true" })
                .Build());

        // The link-local guard of a connector client resolves the host; the stub answers in its place.
        services.AddHttpClient(nameof(CareLinkConnectorService))
            .ConfigurePrimaryHttpMessageHandler(() => receiver)
            .ConfigureAdditionalHttpMessageHandlers((handlers, _) =>
            {
                foreach (var guard in handlers.OfType<LinkLocalGuardHandler>().ToList())
                    handlers.Remove(guard);
            });

        await using var provider = services.BuildServiceProvider();
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(CareLinkConnectorService));
        using var response = await http.GetAsync($"https://carelink.example{sent}");

        capture.Logger.Text.Should().NotContain(line => line.Contains("followed-person"));
        receiver.DisplayUrl.Should().Be($"https://carelink.example{shown}");
    }

    private sealed class Receiver : HttpMessageHandler
    {
        public string? DisplayUrl { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            DisplayUrl = request.Options.TryGetValue(OutboundTelemetry.DisplayUrl, out var shown) ? shown : null;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }
}
