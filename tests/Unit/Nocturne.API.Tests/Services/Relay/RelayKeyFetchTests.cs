using System.Net;
using FluentAssertions;
using Nocturne.API.Services.Relay;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>When a token signed by a key this instance does not hold fetches the relay's keys again.</summary>
[Trait("Category", "Unit")]
public sealed class RelayKeyFetchTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = Eventually.DefaultPatience;
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    private readonly RelayRig _rig = new();
    private readonly KeySetEndpoint _endpoint = new();
    private readonly ListLogger<RelayEntitlements> _log = new();
    private readonly RelayEntitlements _entitlements;

    public RelayKeyFetchTests()
    {
        _entitlements = new RelayEntitlements(
            _rig.Store, new RelayClient(_endpoint, _rig.Options, _rig.Time), _rig.Options, _rig.Time, _log);
        _endpoint.Answer = KeysAsync;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _rig.DisposeAsync();

    [Fact]
    public async Task AfterAFailedFetchTheNextWaitsFiveSeconds()
    {
        _endpoint.Answer = Unavailable;
        (await IsSignedAsync()).Should().BeFalse();
        _log.Warnings.Should().ContainSingle().Which.Should().Contain("signing keys");
        _endpoint.Answer = KeysAsync;

        _rig.Time.Advance(TimeSpan.FromSeconds(5) - Tick);
        (await IsSignedAsync()).Should().BeFalse();
        _endpoint.Requests.Should().Be(1);

        _rig.Time.Advance(Tick);
        (await IsSignedAsync()).Should().BeTrue();
        _endpoint.Requests.Should().Be(2);
    }

    [Fact]
    public async Task AfterASuccessfulFetchTheNextWaitsAMinute()
    {
        (await IsSignedAsync()).Should().BeTrue();
        _rig.Relay.RotateSigningKey();

        _rig.Time.Advance(TimeSpan.FromMinutes(1) - Tick);
        (await IsSignedAsync()).Should().BeFalse();
        _endpoint.Requests.Should().Be(1);

        _rig.Time.Advance(Tick);
        (await IsSignedAsync()).Should().BeTrue();
        _endpoint.Requests.Should().Be(2);
    }

    [Fact]
    public async Task AFetchItsCallerCancelledDoesNotHoldBackTheNext()
    {
        _endpoint.Answer = NeverAsync;
        using var caller = new CancellationTokenSource();
        var cancelled = IsSignedAsync(caller.Token);
        await caller.CancelAsync();
        await FluentActions.Awaiting(() => cancelled.WaitAsync(Wait)).Should().ThrowAsync<OperationCanceledException>();

        _endpoint.Answer = KeysAsync;
        (await IsSignedAsync()).Should().BeTrue();
        _endpoint.Requests.Should().Be(2);
    }

    [Fact]
    public async Task ASuccessfulFetchWhoseCallerCancelledAsItAnsweredHoldsBackTheNext()
    {
        using var caller = new CancellationTokenSource();
        _endpoint.Answer = async ct =>
        {
            var response = await KeysAsync(ct);
            response.Content = new CancellingContent(await response.Content.ReadAsByteArrayAsync(CancellationToken.None), caller);
            return response;
        };
        await IsSignedAsync(caller.Token);
        caller.IsCancellationRequested.Should().BeTrue();
        _rig.Relay.RotateSigningKey();

        (await IsSignedAsync()).Should().BeFalse();
        _endpoint.Requests.Should().Be(1);
    }

    [Fact]
    public async Task AFetchThatTimesOutIsAFailedOne()
    {
        _endpoint.Answer = _ => throw new TaskCanceledException("timed out");
        (await IsSignedAsync()).Should().BeFalse();
        (await IsSignedAsync()).Should().BeFalse();

        _endpoint.Requests.Should().Be(1);
    }

    /// <summary>A charset .NET does not know fails the read with an exception the fetch does not expect.</summary>
    [Fact]
    public async Task AFetchThatFailsUnexpectedlyHoldsBackTheNextToo()
    {
        _endpoint.Answer = async ct =>
        {
            var response = await KeysAsync(ct);
            response.Content.Headers.ContentType!.CharSet = "no-such-charset";
            return response;
        };
        await FluentActions.Awaiting(() => IsSignedAsync()).Should().ThrowAsync<InvalidOperationException>();

        (await IsSignedAsync()).Should().BeFalse();
        _endpoint.Requests.Should().Be(1);
    }

    [Fact]
    public async Task TheGapCountsFromTheFailureNotFromTheStartOfTheFetch()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _endpoint.Answer = async ct =>
        {
            await gate.Task;
            return await Unavailable(ct);
        };
        var first = IsSignedAsync();
        var second = IsSignedAsync();
        _rig.Time.Advance(TimeSpan.FromSeconds(30));
        gate.SetResult();

        (await first.WaitAsync(Wait)).Should().BeFalse();
        (await second.WaitAsync(Wait)).Should().BeFalse();
        _endpoint.Requests.Should().Be(1, "the second caller waited out the fetch that failed");
    }

    [Fact]
    public async Task TheKeysHeldStayInUseAfterAFailedFetch()
    {
        var held = Token();
        (await _entitlements.IsSignedByRelayAsync(held, "JWT", CancellationToken.None)).Should().BeTrue();
        _rig.Relay.RotateSigningKey();
        _rig.Time.Advance(TimeSpan.FromMinutes(1));
        _endpoint.Answer = Unavailable;

        (await IsSignedAsync()).Should().BeFalse();
        (await _entitlements.IsSignedByRelayAsync(held, "JWT", CancellationToken.None)).Should().BeTrue();
        _endpoint.Requests.Should().Be(2);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"keys":[]}""")]
    [InlineData("""{"keys":[{"kty":"RSA","kid":"rsa-1","n":"AQAB","e":"AQAB"},{"kty":"EC","crv":"P-256","kid":"bad","x":"AA","y":"AA"}]}""")]
    public async Task AnAnswerWithNoUsableKeyIsAFailedFetchThatKeepsTheKeysHeld(string keySet)
    {
        var held = Token();
        (await _entitlements.IsSignedByRelayAsync(held, "JWT", CancellationToken.None)).Should().BeTrue();
        _rig.Relay.RotateSigningKey();
        _rig.Time.Advance(TimeSpan.FromMinutes(1));
        _endpoint.Answer = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(keySet) });

        (await IsSignedAsync()).Should().BeFalse();
        (await _entitlements.IsSignedByRelayAsync(held, "JWT", CancellationToken.None)).Should().BeTrue();
        _log.Warnings.Should().ContainSingle().Which.Should().Contain("signing keys");

        _endpoint.Answer = KeysAsync;
        _rig.Time.Advance(TimeSpan.FromSeconds(5) - Tick);
        (await IsSignedAsync()).Should().BeFalse();
        _endpoint.Requests.Should().Be(2);

        _rig.Time.Advance(Tick);
        (await IsSignedAsync()).Should().BeTrue();
        _endpoint.Requests.Should().Be(3);
    }

    private string Token() => _rig.Relay.Mint("instance-1", "jkt", type: "JWT");

    private Task<bool> IsSignedAsync(CancellationToken ct = default) => _entitlements.IsSignedByRelayAsync(Token(), "JWT", ct);

    private Task<HttpResponseMessage> KeysAsync(CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_rig.Relay.KeySet()) });

    private static Task<HttpResponseMessage> Unavailable(CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

    private static async Task<HttpResponseMessage> NeverAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException("The wait ends only by its cancellation.");
    }

    /// <summary>The relay's key set address, which answers with <see cref="Answer"/> and counts its requests.</summary>
    private sealed class KeySetEndpoint : HttpMessageHandler, IHttpClientFactory
    {
        private int _requests;

        public Func<CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } = Unavailable;

        public int Requests => Volatile.Read(ref _requests);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Answer(cancellationToken);
        }
    }

    /// <summary>Content whose caller is cancelled once it is buffered.</summary>
    private sealed class CancellingContent(byte[] content, CancellationTokenSource caller) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(content);
            await caller.CancelAsync();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = content.Length;
            return true;
        }
    }
}
