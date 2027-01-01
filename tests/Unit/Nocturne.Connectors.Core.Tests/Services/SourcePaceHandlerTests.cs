using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

public class SourcePaceHandlerTests
{
    [ConnectorRegistration("PaceTest", "pace-test", "PACETEST", "PaceTest", Manufacturer = null, Relay = false)]
    private sealed class Config : BaseConnectorConfiguration;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly FakeHttpHandler _source = new(_ => FakeHttpHandler.Status(HttpStatusCode.OK));
    private readonly SourcePace _pace;
    private readonly HttpClient _client;

    public SourcePaceHandlerTests()
    {
        _pace = new SourcePace(_clock, () => 1);
        _client = new HttpClient(new SourcePaceHandler(_pace, _clock) { InnerHandler = _source })
        {
            BaseAddress = new Uri("https://source.example.org/"),
        };
    }

    private static IDisposable Sync(int person, bool scheduled = true) =>
        ConnectorCall.Enter(new Guid(person, 0, 0, new byte[8]), new Config(), scheduled);

    private void Answer(HttpStatusCode status) => _source.Otherwise = _ => FakeHttpHandler.Status(status);

    private async Task ShareAsync(params int[] people)
    {
        foreach (var person in people)
        {
            using var call = Sync(person);
            await _client.GetAsync("readings");
        }
    }

    /// <summary>
    /// A connector meets the 429 as it came and each other thing it asks for is still sent, so nobody
    /// else's limit costs it data or changes what it reports.
    /// </summary>
    [Fact]
    public async Task EveryRequestIsSent_AndEveryAnswerHandedOn()
    {
        await ShareAsync(1, 2);
        Answer(HttpStatusCode.TooManyRequests);
        using (Sync(1))
            (await _client.GetAsync("treatments")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        Answer(HttpStatusCode.OK);

        using (Sync(1))
            (await _client.GetAsync("readings")).StatusCode.Should().Be(HttpStatusCode.OK);
        using (Sync(2))
            (await _client.GetAsync("readings")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 3)]
    [InlineData(false, true, 3)]
    public async Task OnlyAScheduledSyncAtASharedAddress_AsksOnceForWhatIsLimited(bool shared, bool scheduled, int asked)
    {
        await ShareAsync(shared ? [1, 2] : [1]);
        Answer(HttpStatusCode.TooManyRequests);
        using var call = Sync(1, scheduled);
        var before = _source.Requests.Count;

        var spent = await ConnectorRetryLoop.RunAsync<string>(
            async (_, _) =>
            {
                await _client.GetAsync("readings");
                return RetryStep<string>.RetryAfterDelay;
            },
            new RecordingRetryDelayStrategy(), maxAttempts: 3, onAttemptsExhausted: attempts => $"{attempts} spent", default);

        (_source.Requests.Count - before).Should().Be(asked);
        spent.Should().Be($"{asked} spent", "the loop reports the limit as it does when its attempts run out");
    }

    [Fact]
    public async Task TheRetryAfterOfTheAnswer_ReachesThePace()
    {
        await ShareAsync(1, 2);
        _source.Otherwise = _ =>
        {
            var response = FakeHttpHandler.Status(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(_clock.GetUtcNow().AddMinutes(3));
            return response;
        };
        await ShareAsync(1);

        _pace.RetryAt(new SourceConnection(new Guid(1, 0, 0, new byte[8]), "pacetest"))
            .Should().BeOnOrAfter(_clock.GetUtcNow().AddMinutes(3));
    }

    private async Task<HttpResponseMessage> AskAsync(int person, HttpStatusCode? limitedWith)
    {
        using var call = Sync(person);
        using var request = new HttpRequestMessage(HttpMethod.Get, "readings");
        if (limitedWith is { } status)
            request.LimitedWith(status);
        return await _client.SendAsync(request);
    }

    /// <summary>Some sources limit with another status, which means something else to other sources and requests.</summary>
    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity, true)]
    [InlineData(HttpStatusCode.UnprocessableEntity, null, false)]
    [InlineData(HttpStatusCode.UnprocessableEntity, HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.TooManyRequests, HttpStatusCode.UnprocessableEntity, true)]
    [InlineData(HttpStatusCode.OK, HttpStatusCode.UnprocessableEntity, false)]
    public async Task TheStatusARequestNamesAsItsLimit_ReachesThePaceAsA429Does(
        HttpStatusCode answered, HttpStatusCode? named, bool limited)
    {
        await ShareAsync(1, 2);
        _source.Otherwise = _ =>
        {
            var response = FakeHttpHandler.Status(answered);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(3));
            return response;
        };

        (await AskAsync(1, named)).StatusCode.Should().Be(answered);

        var turn = _pace.RetryAt(new SourceConnection(new Guid(1, 0, 0, new byte[8]), "pacetest"));
        if (limited)
            turn.Should().BeOnOrAfter(_clock.GetUtcNow().AddMinutes(3));
        else
            turn.Should().BeNull();
    }

    /// <summary>One site may reach a private address that another is refused.</summary>
    [Fact]
    public async Task ATenantWhoseRequestIsNeverSent_DoesNotShareTheAddress()
    {
        _source.Otherwise = _ => throw new OutboundRefusedException("not permitted", isFinal: true);
        var refused = () => ShareAsync(2);
        await refused.Should().ThrowAsync<OutboundRefusedException>();
        Answer(HttpStatusCode.TooManyRequests);

        await ShareAsync(1);

        _pace.RetryAt(new SourceConnection(new Guid(1, 0, 0, new byte[8]), "pacetest")).Should().BeNull();
    }

    /// <summary>The retry handler of a connector client keeps to the same rule as the loop.</summary>
    [Fact]
    public async Task TheRetryHandler_DoesNotAskAgainForWhatIsLimited()
    {
        var services = new ServiceCollection();
        services.AddHttpClient("paced")
            .ConfigureConnectorClient("https://203.0.113.1", addResilience: true)
            .ConfigurePrimaryHttpMessageHandler(() => _source);
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("paced");
        using (Sync(2))
            await client.GetAsync("readings");
        Answer(HttpStatusCode.TooManyRequests);
        using var call = Sync(1);

        (await client.GetAsync("readings")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        _source.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task AfterALimit_AnotherFailureIsStillTriedAgain()
    {
        await ShareAsync(1, 2);
        using var call = Sync(1);
        Answer(HttpStatusCode.TooManyRequests);
        await _client.GetAsync("treatments");
        Answer(HttpStatusCode.ServiceUnavailable);
        await _client.GetAsync("readings");

        ConnectorCall.Current!.IsLimited.Should().BeFalse();
    }
}
