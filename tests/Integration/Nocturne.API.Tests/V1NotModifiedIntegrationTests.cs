using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v1 304 ends at its headers and leaves the poller's keep-alive connection open.
/// </summary>
/// <remarks>
/// <see cref="Nocturne.API.Extensions.NotModifiedExtensions.NotModified"/> says what a body costs. <see cref="HttpClient"/>
/// never shows the body of a 304, and quietly opens another connection when it notices the close in time, so these
/// tests count the connections it opened.
/// </remarks>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class V1NotModifiedIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string ProfileId = "5f8d0c1e8a7b4c3d9e5f7201";
    private const string EntryId = "5f8d0c1e8a7b4c3d9e5f7301";

    [Theory]
    [InlineData("/api/v1/profile/current")]
    [InlineData("/api/v1/profile/" + ProfileId)]
    [InlineData("/api/v1/profile")]
    [InlineData("/api/v1/entries/current")]
    [InlineData("/api/v1/entries/" + EntryId)]
    [InlineData("/api/v1/entries/sgv.json")]
    [InlineData("/api/v1/entries.json")]
    public async Task NotModified_HasNoBody_AndTheNextWriteUsesTheSameConnection(string path)
    {
        await UploadAsync(AuthenticatedClient);
        // A profile read sends Last-Modified once the second of the last write is over; the commit margin is zero here.
        await Task.Delay(TimeSpan.FromMilliseconds(1100));

        var connections = 0;
        using var client = Fixture.CreateHttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (context, ct) =>
            {
                Interlocked.Increment(ref connections);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(context.DnsEndPoint, ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        });
        client.DefaultRequestHeaders.Add("api-secret", TestApiSecret);

        using var read = await client.GetAsync(path);
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        var lastModified = read.Content.Headers.LastModified;
        lastModified.Should().NotBeNull();

        using var conditional = new HttpRequestMessage(HttpMethod.Get, path);
        conditional.Headers.IfModifiedSince = lastModified;
        using var notModified = await client.SendAsync(conditional);

        notModified.StatusCode.Should().Be(HttpStatusCode.NotModified);
        notModified.Content.Headers.LastModified.Should().Be(lastModified);

        await UploadAsync(client);
        connections.Should().Be(1, "a 304 must not cost the poller its connection");
        notModified.Content.Headers.ContentType.Should().BeNull("a 304 describes no body");
    }

    private static async Task UploadAsync(HttpClient client)
    {
        // A whole second, since Last-Modified names one and an entry's 304 compares to the millisecond.
        var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds());
        var iso = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

        using var entries = await client.PostAsJsonAsync("/api/v1/entries", new[]
        {
            new { _id = EntryId, type = "sgv", sgv = 120, date = at.ToUnixTimeMilliseconds(), dateString = iso },
        });
        entries.StatusCode.Should().Be(HttpStatusCode.OK, await entries.Content.ReadAsStringAsync());

        using var profile = await client.PostAsync("/api/v1/profile", JsonContent.Create(JsonSerializer.Deserialize<JsonElement>(
            $$"""
            {
              "_id": "{{ProfileId}}", "defaultProfile": "Default", "startDate": "{{iso}}", "units": "mg/dl",
              "store": {
                "Default": {
                  "dia": 5, "carbs_hr": 17, "delay": 0, "timezone": "Europe/Berlin", "units": "mg/dl",
                  "basal": [{ "time": "00:00", "value": 0.9, "timeAsSeconds": 0 }]
                }
              }
            }
            """)));
        profile.StatusCode.Should().Be(HttpStatusCode.OK, await profile.Content.ReadAsStringAsync());
    }
}
