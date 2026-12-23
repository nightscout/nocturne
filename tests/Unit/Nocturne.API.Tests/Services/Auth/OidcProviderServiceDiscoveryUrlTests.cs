using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Configuration;
using Nocturne.API.Services.Relay;
using Moq;

namespace Nocturne.API.Tests.Services.Auth;

public class OidcProviderServiceDiscoveryUrlTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"issuer":"https://idp.example","code_challenge_methods_supported":["plain","S256"]}"""),
            });
        }
    }

    [Theory]
    [InlineData("https://idp.example")]
    [InlineData("https://idp.example/")]
    [Trait("Category", "Unit")]
    public async Task The_discovery_document_is_fetched_from_one_well_known_address_whatever_the_slash(string issuer)
    {
        var handler = new RecordingHandler();
        var factory = new Moq.Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("OidcProvider")).Returns(new HttpClient(handler));
        var config = new OidcProviderConfig { Name = "Idp", IssuerUrl = issuer, ClientId = "c" };
        var id = Guid.CreateVersion7();
        var ids = new ConfiguredOidcProviderIds();
        ids.Replace(["https://idp.example"], new Dictionary<string, Guid> { ["https://idp.example"] = id });
        var service = new OidcProviderService(
            Moq.Mock.Of<IOidcProviderRepository>(),
            factory.Object,
            NullLogger<OidcProviderService>.Instance,
            new EphemeralDataProtectionProvider(),
            Options.Create(new OidcOptions { Providers = [config] }),
            ids, Mock.Of<IRelaySignIn>());

        var document = await service.GetDiscoveryDocumentAsync(id);

        handler.Requested.Should().ContainSingle().Which.AbsoluteUri
            .Should().Be("https://idp.example/.well-known/openid-configuration");
        document!.CodeChallengeMethodsSupported.Should().Equal("plain", "S256");
    }
}
