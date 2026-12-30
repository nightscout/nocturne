using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Extensions;

/// <summary>A connector's client reads an answer up to its limit, however the answer is read (<see cref="ResponseSizeHandler"/>).</summary>
public class ConnectorClientResponseSizeTests
{
    private const int Limit = 1000;

    public static TheoryData<string, Func<HttpClient, Task<int>>> Reads => new()
    {
        { "buffered", async client => (await client.GetByteArrayAsync("/")).Length },
        { "stream", async client =>
            {
                using var response = await client.GetAsync("/", HttpCompletionOption.ResponseHeadersRead);
                await using var body = await response.Content.ReadAsStreamAsync();
                using var copy = new MemoryStream();
                await body.CopyToAsync(copy);
                return (int)copy.Length;
            }
        },
        { "copy", async client =>
            {
                using var response = await client.GetAsync("/", HttpCompletionOption.ResponseHeadersRead);
                using var copy = new MemoryStream();
                await response.Content.CopyToAsync(copy);
                return (int)copy.Length;
            }
        },
    };

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task AnAnswerAtTheLimit_IsRead(string _, Func<HttpClient, Task<int>> read)
    {
        using var provider = Provider(Limit);

        (await read(Client(provider))).Should().Be(Limit);
    }

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task AnAnswerPastTheLimit_EndsTheRead(string _, Func<HttpClient, Task<int>> read)
    {
        using var provider = Provider(Limit + 1);

        var reading = () => read(Client(provider));

        var failure = (await reading.Should().ThrowAsync<HttpRequestException>()).Which;
        ConnectorFaults.ReasonOf(failure).Should().Be(ConnectorSyncReason.AnswerUnreadable);
    }

    [Fact]
    public async Task TheHeadersOfAnAnswer_AreKept()
    {
        using var provider = Provider(10);

        using var response = await Client(provider).GetAsync("/");

        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        response.Content.Headers.ContentLength.Should().Be(10);
    }

    private static HttpClient Client(IServiceProvider provider) =>
        provider.GetRequiredService<IHttpClientFactory>().CreateClient("test");

    private static ServiceProvider Provider(int length)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient("test")
            .ConfigureConnectorClient("https://203.0.113.10", maxResponseBytes: Limit)
            .ConfigurePrimaryHttpMessageHandler(() => new Answering(length));
        return services.BuildServiceProvider();
    }

    private sealed class Answering(int length) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[length]) { Headers = { { "Content-Type", "application/json" } } },
            });
    }
}
