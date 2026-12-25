using System.Net;
using FluentAssertions;
using Nocturne.Connectors.MyLife.Services;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Services;

public class MyLifeRestClientTests
{
    [Fact]
    public async Task AuthenticateAsync_ReturnsTheAnswerAndLogsNothingOfIt()
    {
        var logger = new ListLogger<MyLifeRestClient>();
        var client = new MyLifeRestClient(new HttpClient(new Answering()), logger);

        var answer = await client.AuthenticateAsync("https://mylife.example", "login", "password", CancellationToken.None);

        answer.Should().Contain("s3cret");
        logger.Text.Should().NotBeEmpty().And.NotContain(text => text.Contains("s3cret"));
    }

    private sealed class Answering : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"token":"s3cret"}"""),
            });
    }
}
