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

    /// <summary>
    /// A poll that arrives while the site restarts is answered, whichever of the two the site takes first. One
    /// taken for a session of the run before and held in the run after would never be, and its client would
    /// never learn that the session is lost.
    /// </summary>
    [Fact]
    public async Task APollARestartOvertakes_IsAnsweredThatItsSessionIsUnknown()
    {
        var site = new EngineIoSite();
        await using var app = await site.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        for (var round = 0; round < 40; round++)
        {
            var sessions = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => OpenAsync(http)));
            var arrived = site.Requests.Count;
            var polls = sessions.Select(sid => http.GetAsync($"/?sid={sid}")).ToList();
            SpinWait.SpinUntil(() => site.Requests.Count > arrived + round % 32);
            site.Restart();

            foreach (var answer in await Task.WhenAll(polls).WaitAsync(Eventually.DefaultPatience))
                answer.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        }
    }

    private static async Task<string> OpenAsync(HttpClient http)
    {
        var handshake = await http.GetStringAsync("/");
        return System.Text.Json.JsonDocument.Parse(handshake[1..]).RootElement.GetProperty("sid").GetString()!;
    }
}
