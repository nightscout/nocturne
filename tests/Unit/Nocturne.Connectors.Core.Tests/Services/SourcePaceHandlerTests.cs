using System.Net;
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
