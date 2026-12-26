using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

public class SourcePaceHandlerTests
{
    [ConnectorRegistration("PaceTest", "pace-test", "PACETEST", "PaceTest", Manufacturer = null, Relay = false)]
    private sealed class Config : BaseConnectorConfiguration;

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly FakeHttpHandler _source = new(_ => FakeHttpHandler.Status(HttpStatusCode.OK));
    private readonly HttpClient _client;

    public SourcePaceHandlerTests() =>
        _client = new HttpClient(new SourcePaceHandler(new SourcePace(_clock, () => 1), _clock) { InnerHandler = _source })
        {
            BaseAddress = new Uri("https://source.example.org/"),
        };

    private async Task<HttpResponseMessage> AskAsync(int person, bool scheduled = true)
    {
        using var call = ConnectorCall.Enter(new Guid(person, 0, 0, new byte[8]), new Config(), scheduled);
        return await _client.GetAsync("readings");
    }

    private void Limit(TimeSpan? retryAfter = null) => _source.Otherwise = _ =>
    {
        var response = FakeHttpHandler.Status(HttpStatusCode.TooManyRequests);
        if (retryAfter is { } wait)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(wait);
        return response;
    };

    private void Open() => _source.Otherwise = _ => FakeHttpHandler.Status(HttpStatusCode.OK);

    [Fact]
    public async Task AScheduledSyncAtASharedAddress_EndsOnThe429_AndTheOthersAreNotSent()
    {
        await AskAsync(1);
        await AskAsync(2);
        Limit();

        var refused = await FluentActions.Awaiting(() => AskAsync(1)).Should().ThrowAsync<SourceFetchException>();
        refused.Which.Reason.Should().Be(ConnectorSyncReason.RateLimited);
        refused.Which.Status.Should().Be(429);
        var sent = _source.Requests.Count;

        await FluentActions.Awaiting(() => AskAsync(2)).Should().ThrowAsync<SourceFetchException>();
        _source.Requests.Should().HaveCount(sent, "the address is held");
    }

    [Fact]
    public async Task ASyncAPersonWaitsFor_GetsThe429_AndItsNextAttemptWaitsOutTheHold()
    {
        await AskAsync(2);
        Limit();
        (await AskAsync(1, scheduled: false)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        Open();
        var sent = _source.Requests.Count;

        var again = AskAsync(1, scheduled: false);
        again.IsCompleted.Should().BeFalse();
        _source.Requests.Should().HaveCount(sent);
        _clock.Advance(SourcePace.FirstHold);

        (await again).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AConnectionThatIsAlone_GetsThe429_AndWaitsForWhatIsLeftOfRetryAfter()
    {
        Limit(TimeSpan.FromSeconds(60));
        (await AskAsync(1)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        Open();
        _clock.Advance(TimeSpan.FromSeconds(30));

        var again = AskAsync(1);
        _clock.Advance(TimeSpan.FromSeconds(29));
        again.IsCompleted.Should().BeFalse();
        _clock.Advance(TimeSpan.FromSeconds(1));

        (await again).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ARetryAfterTooLongToWaitOut_EndsTheSyncWithoutARequest()
    {
        Limit(TimeSpan.FromMinutes(10));
        await AskAsync(1);

        await FluentActions.Awaiting(() => AskAsync(1)).Should().ThrowAsync<SourceFetchException>();

        _source.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ARequestOutsideASync_IsNotPaced()
    {
        await AskAsync(1);
        await AskAsync(2);
        Limit();
        await FluentActions.Awaiting(() => AskAsync(1)).Should().ThrowAsync<SourceFetchException>();

        (await _client.GetAsync("verify")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }
}
