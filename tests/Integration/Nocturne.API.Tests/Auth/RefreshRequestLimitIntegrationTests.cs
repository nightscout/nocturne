using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.RateLimiting;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>The limits of <c>/api/oauth/token</c> through the whole pipeline.</summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class RefreshRequestLimitIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const int CodePermitLimit = 30;

    [Fact]
    public async Task A_hundred_refreshes_from_one_address_get_their_tokens_and_one_token_sent_too_often_is_refused()
    {
        var token = await IssuedTokenAsync();
        using var phones = ClientAt(FreshAddress());

        for (var i = 0; i < 100; i++)
        {
            using var refreshed = await RefreshAsync(phones, token);
            refreshed.StatusCode.Should().Be(HttpStatusCode.OK, "refresh {0} of 100", i + 1);
            token = (string)(await refreshed.Content.ReadFromJsonAsync<JsonObject>())!["refresh_token"]!;
        }

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i <= RefreshRequestLimiter.PermitLimit; i++)
        {
            using var response = await RefreshAsync(phones, "sent-again-and-again");
            statuses.Add(response.StatusCode);
        }

        statuses.SkipLast(1).Should().OnlyContain(s => s == HttpStatusCode.BadRequest, "each reaches the endpoint, which does not know the token");
        statuses[^1].Should().Be(HttpStatusCode.TooManyRequests);
        using var after = await RefreshAsync(phones, token);
        after.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Code_exchange_keeps_its_limit_for_each_address()
    {
        using var phones = ClientAt(FreshAddress());
        using (var refresh = await RefreshAsync(phones, "unknown"))
            refresh.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        for (var i = 0; i <= CodePermitLimit; i++)
        {
            using var response = await phones.PostAsync("/api/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = $"code-{i}",
                ["code_verifier"] = "v",
                ["redirect_uri"] = "http://localhost:9999/callback",
                ["client_id"] = "none",
            }));
            response.StatusCode.Should().Be(i < CodePermitLimit ? HttpStatusCode.BadRequest : HttpStatusCode.TooManyRequests);
        }
    }

    /// <summary>Request decompression takes the header away, so the refresh limit must look at the request before it.</summary>
    [Fact]
    public async Task A_compressed_refresh_falls_under_the_limit_of_code_exchange()
    {
        using var phones = ClientAt(FreshAddress());
        for (var i = 0; i <= CodePermitLimit; i++)
        {
            using var packed = new MemoryStream();
            await using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
                await gzip.WriteAsync(Encoding.ASCII.GetBytes($"grant_type=refresh_token&refresh_token=unknown-{i}"));
            using var content = new ByteArrayContent(packed.ToArray());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
            content.Headers.ContentEncoding.Add("gzip");

            using var response = await phones.PostAsync("/api/oauth/token", content);

            response.StatusCode.Should().Be(i < CodePermitLimit ? HttpStatusCode.BadRequest : HttpStatusCode.TooManyRequests);
        }
    }

    private async Task<string> IssuedTokenAsync()
    {
        using var session = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(session);
        return (await AuthTestHelpers.ExecutePkceFlowAsync(session, clientId, scope: "glucose.read")).RefreshToken!;
    }

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, string token) =>
        client.PostAsync("/api/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = token,
        }));

    private HttpClient ClientAt(string address)
    {
        var client = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        client.DefaultRequestHeaders.Remove(ServiceNames.Headers.ClientIp);
        client.DefaultRequestHeaders.Remove(ServiceNames.Headers.ClientIpSignature);
        client.DefaultRequestHeaders.Add(ServiceNames.Headers.ClientIp, address);
        client.DefaultRequestHeaders.Add(ServiceNames.Headers.ClientIpSignature,
            ClientAddressSignature.Of(address, ApiIntegrationTestFixture.InstanceKey));
        return client;
    }

    /// <summary>An address whose /64 no other test presents.</summary>
    private static string FreshAddress()
    {
        var bytes = RandomNumberGenerator.GetBytes(4);
        return $"2001:db8:{bytes[0]:x2}{bytes[1]:x2}:{bytes[2]:x2}{bytes[3]:x2}::1";
    }
}
