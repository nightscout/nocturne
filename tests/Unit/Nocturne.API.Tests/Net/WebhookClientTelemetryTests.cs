using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Constants;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Net;

/// <summary>
/// The path and query of a webhook URL can be its only credential, so no client that posts to one
/// writes the request URI to the log, and its spans show the origin, as registered for the running API.
/// </summary>
[Trait("Category", "Unit")]
public class WebhookClientTelemetryTests
{
    private const string ControlClient = "client-with-default-logging";

    [Theory]
    [InlineData(WebhookRequestSender.HttpClientName)]
    [InlineData(OperatorWebhook.AccountLinkClient)]
    [InlineData(OperatorWebhook.SlugValidationClient)]
    [InlineData(OperatorWebhook.UsernameValidationClient)]
    [InlineData(OperatorWebhook.ReferralLinkClient)]
    [InlineData(OperatorWebhook.EmailConfirmedClient)]
    public async Task A_request_shows_only_its_origin(string client)
    {
        var (lines, displayUrl) = await SendThroughAsync(client);

        lines.Should().NotContain(line => line.Contains("s3cret"));
        displayUrl.Should().Be("https://hooks.example:8443");
    }

    [Fact]
    public async Task A_client_without_the_mark_would_have_logged_the_path()
    {
        var (lines, displayUrl) = await SendThroughAsync(ControlClient);

        lines.Should().Contain(line => line.Contains("s3cret-path"));
        displayUrl.Should().BeNull();
    }

    private static async Task<(IReadOnlyList<string> Lines, string? DisplayUrl)> SendThroughAsync(string client)
    {
        var capture = new ListLoggerProvider();
        var receiver = new Receiver();
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        services.AddAuthenticationAndIdentity(configuration);
        services.AddAlertingAndMonitoring(configuration);
        services.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(() => receiver);

        await using var provider = services.BuildServiceProvider();
        using var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient(client);
        using var response = await http.PostAsync(
            "https://hooks.example:8443/services/s3cret-path?key=s3cret-query", new StringContent("{}"));

        return (capture.Logger.Text, receiver.DisplayUrl);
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
