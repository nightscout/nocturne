using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.TestDoubles;

public class EngineIoSiteTests
{
    [Fact]
    public async Task APollHeldForAnEarlierSessionDoesNotTakeALaterSessionsConnect()
    {
        var site = new EngineIoSite();
        await using var app = await site.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var earlier = await OpenAsync(http);
        var heldPoll = http.GetStringAsync($"/?sid={earlier}");
        var later = await OpenAsync(http);

        await http.PostAsync($"/?sid={later}", new StringContent("40"));
        var answer = await http.GetStringAsync($"/?sid={later}").WaitAsync(Eventually.DefaultPatience);

        later.Should().NotBe(earlier);
        answer.Should().StartWith("40");
        heldPoll.IsCompleted.Should().BeFalse();
    }

    private static async Task<string> OpenAsync(HttpClient http)
    {
        var handshake = await http.GetStringAsync("/");
        return System.Text.Json.JsonDocument.Parse(handshake[1..]).RootElement.GetProperty("sid").GetString()!;
    }
}
