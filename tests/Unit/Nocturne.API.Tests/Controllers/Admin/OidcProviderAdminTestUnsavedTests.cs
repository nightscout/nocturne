using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Xunit;

namespace Nocturne.API.Tests.Controllers.Admin;

/// <summary>
/// Testing an unsaved provider reads the discovery document at the stored form of the issuer.
/// </summary>
[Trait("Category", "Unit")]
public sealed class OidcProviderAdminTestUnsavedTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Uri? Requested { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requested = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"issuer":"https://idp.example"}"""),
            });
        }
    }

    [Theory]
    [InlineData("https://idp.example")]
    [InlineData("https://idp.example/")]
    [InlineData("  https://idp.example//  ")]
    public async Task TestUnsaved_ReadsTheDiscoveryDocumentAtTheStoredIssuer(string issuer)
    {
        var handler = new RecordingHandler();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("OidcProvider")).Returns(new HttpClient(handler));
        var controller = new OidcProviderAdminController(
            Mock.Of<IOidcProviderService>(), Mock.Of<ISubjectRepository>(), factory.Object, Microsoft.Extensions.Logging.Abstractions.NullLogger<Nocturne.API.Controllers.V4.TenantAdmin.OidcProviderAdminController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var result = await controller.TestUnsaved(new TestProviderRequest(issuer));

        handler.Requested.Should().Be(new Uri("https://idp.example/.well-known/openid-configuration"));
        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<OidcProviderTestResult>()
            .Which.Success.Should().BeTrue();
    }
}
