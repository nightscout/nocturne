using System.Net;
using System.Text.Json;
using FluentAssertions;
using Nocturne.Tests.Shared.Apns;
using Xunit;

namespace Nocturne.Infrastructure.Apns.Tests;

/// <summary>
/// The fake server refuses what Apple refuses. Without that, a client that breaks Apple's rules would pass here.
/// </summary>
[Trait("Category", "Unit")]
public class FakeAppleServerTests : AppleTest
{
    private HttpMessageInvoker _oneConnection = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _oneConnection = new HttpMessageInvoker(Apple.Lead(ApnsClient.CreateHandler()));
    }

    public override async Task DisposeAsync()
    {
        _oneConnection.Dispose();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task A_second_team_on_a_connection_is_refused()
    {
        var first = await TokenAsync(Key);
        (await PostAsync(first)).Should().Be((200, null));

        (await PostAsync(await TokenAsync(MakeKey(OtherTeam, "KEY0000002")))).Should().Be((403, "InvalidProviderToken"));

        (await PostAsync(first)).Should().Be((200, null), "the first team keeps the connection");
        Apple.Received.Where(push => push.Topic() == "direct").Select(push => push.Connection).Distinct()
            .Should().ContainSingle();
    }

    [Fact]
    public async Task A_second_key_on_a_connection_is_refused()
    {
        await PostAsync(await TokenAsync(Key));

        (await PostAsync(await TokenAsync(MakeKey(Team, "KEY0000002")))).Should().Be((403, "UnrelatedKeyIdInToken"));
    }

    [Theory]
    [InlineData(19, 429, "TooManyProviderTokenUpdates")]
    [InlineData(20, 200, null)]
    public async Task A_new_token_on_a_connection_is_refused_within_twenty_minutes(int minutes, int status, string? reason)
    {
        await PostAsync(await TokenAsync(Key));
        Clock.Advance(TimeSpan.FromMinutes(minutes));

        (await PostAsync(await TokenAsync(Key))).Should().Be((status, reason));
    }

    [Fact]
    public async Task A_token_older_than_an_hour_is_refused()
    {
        var token = await TokenAsync(Key);
        Clock.Advance(TimeSpan.FromMinutes(61));

        (await PostAsync(token)).Should().Be((403, "ExpiredProviderToken"));
    }

    [Fact]
    public async Task A_token_of_a_key_that_the_team_does_not_have_is_refused()
    {
        var good = await TokenAsync(Key);
        MakeKey(Team, KeyId);

        (await PostAsync(good)).Should().Be((403, "InvalidProviderToken"));
        (await PostAsync("nonsense")).Should().Be((403, "InvalidProviderToken"));
        (await PostAsync("a.b.c")).Should().Be((403, "InvalidProviderToken"));
        (await PostAsync("e30.e30.e30")).Should().Be((403, "InvalidProviderToken"));
        (await PostAsync(null)).Should().Be((403, "MissingProviderToken"));
    }

    [Fact]
    public async Task Another_host_than_Apple_is_not_reached()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.org/")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        await _oneConnection.Awaiting(http => http.SendAsync(request, CancellationToken.None))
            .Should().ThrowAsync<Exception>().WithMessage("*not an address of Apple*");
    }

    /// <summary>A signed token as a client of its own makes it.</summary>
    private async Task<string> TokenAsync(ApnsKey key)
    {
        using var client = NewClient();
        await SendAsync(Push(key), client);
        return Jwt(Apple.Received[^1]);
    }

    private async Task<(int Status, string? Reason)> PostAsync(string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.push.apple.com/3/device/{NewToken()}")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent("{}"),
        };
        request.Headers.Add("apns-topic", "direct");
        if (token is not null)
            request.Headers.Add("authorization", $"bearer {token}");
        using var response = await _oneConnection.SendAsync(request, CancellationToken.None);
        var body = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode,
            body.Length == 0 ? null : JsonDocument.Parse(body).RootElement.GetProperty("reason").GetString());
    }
}

file static class Pushes
{
    public static string? Topic(this ReceivedPush push) => push.Headers.GetValueOrDefault("apns-topic");
}
