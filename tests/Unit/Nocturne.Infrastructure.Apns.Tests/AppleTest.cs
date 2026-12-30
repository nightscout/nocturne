using System.Security.Cryptography;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Apns.Tests;

/// <summary>A client that sends to a fake Apple server, both on a clock that the test moves.</summary>
public abstract class AppleTest : IAsyncLifetime
{
    protected const string Team = "TEAM000001";
    protected const string KeyId = "KEY0000001";
    protected const string OtherTeam = "TEAM000002";

    protected static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    protected TimerObservingClock Clock { get; } = new(Start);
    protected FakeAppleServer Apple { get; private set; } = null!;
    protected ApnsKey Key { get; private set; } = null!;
    private protected ApnsClient Client { get; private set; } = null!;

    public virtual async Task InitializeAsync()
    {
        Apple = await FakeAppleServer.StartAsync(Clock);
        Key = MakeKey(Team, KeyId);
        Client = NewClient();
    }

    public virtual async Task DisposeAsync()
    {
        Client.Dispose();
        await Apple.DisposeAsync();
    }

    protected ApnsKey MakeKey(string team, string keyId) => new(team, keyId, Apple.MakeKey(team, keyId));

    private protected ApnsClient NewClient(int maxPools = 256, int maxTokens = 1024) =>
        new(Clock, () => Apple.Lead(ApnsClient.CreateHandler()), maxPools, maxTokens);

    protected ApnsPush Push(ApnsKey? key = null) => new()
    {
        Key = key ?? Key,
        Environment = ApnsEnvironment.Production,
        Token = NewToken(),
        Topic = "org.example.app",
        PushType = "alert",
        Priority = ApnsPriority.Immediate,
        Payload = """{"aps":{"alert":"Hello"}}""",
    };

    protected static string NewToken() => RandomNumberGenerator.GetHexString(64, lowercase: true);

    private protected Task<ApnsResult> SendAsync(ApnsPush? push = null, ApnsClient? client = null) =>
        (client ?? Client).SendAsync(push ?? Push(), CancellationToken.None).WaitAsync(Eventually.DefaultPatience);

    protected static string Jwt(ReceivedPush push) => push.Headers["authorization"]["bearer ".Length..];

    /// <summary>Returns when <paramref name="count"/> tries have started, each with its own limit.</summary>
    protected Task TriesAsync(int count) =>
        Clock.WaitForCreatedAsync(count, timer => timer.DueTime == ApnsClient.AttemptTimeout, $"try {count}");

    protected Task ReceivedAsync(int count) =>
        Eventually.UntilAsync($"push {count} at Apple", () => Apple.Received.Count >= count);
}
