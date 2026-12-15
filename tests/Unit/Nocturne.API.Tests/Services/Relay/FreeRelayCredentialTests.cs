using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Services;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Models.Content;
using Nocturne.Core.Models.Translations;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The free relays (support issues, translations, content) go to nocturne.run anonymously: with
/// Nocturne Relay connected and its client registered in the same container, their requests carry
/// no relay key, instance id, entitlement token, proof or <c>Authorization</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class FreeRelayCredentialTests : IAsyncLifetime
{
    private readonly RelayRig _rig = new();
    private readonly List<Recorded> _requests = [];
    private ServiceProvider _provider = null!;
    private IHttpClientFactory _clients = null!;

    private sealed record Recorded(string Url, IReadOnlyDictionary<string, string> Headers, string Body);

    public async Task InitializeAsync()
    {
        await _rig.ConnectAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.ConfigureHttpClientDefaults(builder => builder.AddHttpMessageHandler(() => new Recorder(_requests)));
        services.AddRelay(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Relay:BaseUrl"] = FakeRelay.BaseUrl })
            .Build(), Mock.Of<IHostEnvironment>(host => host.EnvironmentName == Environments.Development));
        services.AddSingleton<IRelayRegistrationStore>(_rig.Store);
        _provider = services.BuildServiceProvider();
        _clients = _provider.GetRequiredService<IHttpClientFactory>();
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _rig.DisposeAsync();
    }

    [Fact]
    public async Task TheRelayClientInTheSameContainerSignsItsRequests()
    {
        var registration = _rig.Store.Current;
        var client = _provider.GetRequiredService<RelayClient>();

        await client.DisconnectAsync(registration.Key!, registration.EntitlementToken!, CancellationToken.None);

        var request = _requests.Should().ContainSingle().Subject;
        request.Headers.Should().ContainKey("DPoP");
        request.Headers["Authorization"].Should().Be("DPoP " + registration.EntitlementToken);
    }

    [Fact]
    public async Task ARelayedSupportIssueCarriesNoRelayCredential()
    {
        var service = new GitHubIssueService(
            _clients, Options.Create(new GitHubIssueOptions()), NullLogger<GitHubIssueService>.Instance);
        using var content = new MultipartFormDataContent { { new StringContent("The chart is blank"), "title" } };

        await service.RelayAsync(content, CancellationToken.None);

        CarriesNoRelayCredential("https://nocturne.run/api/v4/support/relay");
    }

    [Fact]
    public async Task ARelayedTranslationCarriesNoRelayCredential()
    {
        var service = new GitHubTranslationService(
            new GitHubPrClient(_clients, NullLogger<GitHubPrClient>.Instance),
            _clients,
            Options.Create(new GitHubContributionOptions()),
            NullLogger<GitHubTranslationService>.Instance);

        await service.RelayAsync(
            new TranslationContributionRequest
            {
                Locale = "fr",
                Entries = [new TranslationEntryDto { MsgId = "Save", Translations = ["Enregistrer"] }],
                Contributor = new ContributionContributorDto { Name = "Contributor" },
            },
            CancellationToken.None);

        CarriesNoRelayCredential("https://nocturne.run/api/v4/translations/relay");
    }

    [Fact]
    public async Task ARelayedContentContributionCarriesNoRelayCredential()
    {
        var service = new GitHubContentService(
            new GitHubPrClient(_clients, NullLogger<GitHubPrClient>.Instance),
            _clients,
            Options.Create(new GitHubContributionOptions()),
            NullLogger<GitHubContentService>.Instance);

        await service.RelayAsync(
            new ContentContributionRequest
            {
                Path = "src/Web/packages/portal/src/content/docs/start.svx",
                Content = "# Start",
                Title = "Start",
                Contributor = new ContributionContributorDto { Name = "Contributor" },
            },
            CancellationToken.None);

        CarriesNoRelayCredential("https://nocturne.run/api/v4/content/relay");
    }

    private void CarriesNoRelayCredential(string url)
    {
        var registration = _rig.Store.Current;
        var request = _requests.Should().ContainSingle().Subject;
        request.Url.Should().Be(url);
        request.Headers.Keys.Should().NotContain(
            name => name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || name.Equals("DPoP", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("X-Relay", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("X-Nocturne", StringComparison.OrdinalIgnoreCase));

        var everything = request.Url + "\n"
            + string.Join("\n", request.Headers.Select(h => $"{h.Key}: {h.Value}")) + "\n"
            + request.Body;
        foreach (var secret in new[]
                 {
                     registration.InstanceId!,
                     registration.EntitlementToken!,
                     registration.Key!.Thumbprint,
                     registration.Key.PublicJwk.X,
                     Convert.ToBase64String(registration.Key.Pkcs8PrivateKey),
                 })
        {
            everything.Should().NotContain(secret);
        }
    }

    /// <summary>Records each request and answers it, so nothing leaves the test.</summary>
    private sealed class Recorder(List<Recorded> requests) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers
                .Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value));
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (requests)
                requests.Add(new Recorded(request.RequestUri!.ToString(), headers, body));

            return request.Method == HttpMethod.Delete
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }
}
