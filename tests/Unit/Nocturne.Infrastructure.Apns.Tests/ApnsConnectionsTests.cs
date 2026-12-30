using FluentAssertions;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Apns.Tests;

[Trait("Category", "Unit")]
public class ApnsConnectionsTests : AppleTest
{
    [Fact]
    public async Task Two_teams_that_send_at_the_same_time_each_have_their_own_connection()
    {
        var other = MakeKey(OtherTeam, "KEY0000002");
        var both = new TaskCompletionSource<AppleAnswer?>();
        Apple.Answer = _ =>
        {
            if (Apple.Received.Count == 2)
                both.TrySetResult(null);
            return both.Task;
        };

        var results = await Task.WhenAll(SendAsync(), SendAsync(Push(other)));

        results.Should().OnlyContain(result => result.Outcome == ApnsOutcome.Accepted);
        Apple.Received.Select(push => push.Connection).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task Two_teams_that_take_turns_are_never_refused_for_the_connection()
    {
        var other = MakeKey(OtherTeam, "KEY0000002");

        for (var i = 0; i < 3; i++)
        {
            (await SendAsync()).Outcome.Should().Be(ApnsOutcome.Accepted);
            (await SendAsync(Push(other))).Outcome.Should().Be(ApnsOutcome.Accepted);
        }

        Apple.Connections.Should().Be(2);
    }

    [Fact]
    public async Task Two_keys_of_a_team_do_not_share_a_connection()
    {
        var second = MakeKey(Team, "KEY0000002");

        (await SendAsync()).Outcome.Should().Be(ApnsOutcome.Accepted);
        (await SendAsync(Push(second))).Outcome.Should().Be(ApnsOutcome.Accepted);

        Apple.Connections.Should().Be(2);
    }

    [Fact]
    public async Task A_new_private_key_under_a_known_id_does_not_use_what_the_old_one_left()
    {
        (await SendAsync()).Outcome.Should().Be(ApnsOutcome.Accepted);
        var corrected = MakeKey(Team, KeyId);

        (await SendAsync(Push(corrected))).Outcome.Should().Be(ApnsOutcome.Accepted);

        Apple.Received.Select(push => push.Connection).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task Both_environments_of_a_team_have_their_own_connection()
    {
        await SendAsync();
        await SendAsync(Push() with { Environment = ApnsEnvironment.Sandbox });

        Apple.Connections.Should().Be(2);
    }

    [Fact]
    public async Task A_team_keeps_its_connection_also_after_a_refusal()
    {
        Apple.Answer = _ => Task.FromResult<AppleAnswer?>(AppleAnswer.Refusal(400, "BadDeviceToken"));
        await SendAsync();
        Apple.Answer = null;

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => SendAsync()));

        Apple.Connections.Should().Be(1);
    }

    [Fact]
    public void A_connection_stays_open_for_hours_and_a_dead_one_shows_within_one_try()
    {
        using var handler = ApnsClient.CreateHandler();

        handler.PooledConnectionIdleTimeout.Should().BeGreaterThanOrEqualTo(TimeSpan.FromHours(1));
        handler.PooledConnectionLifetime.Should().BeGreaterThanOrEqualTo(handler.PooledConnectionIdleTimeout);
        var runtimeLooksEvery = TimeSpan.FromSeconds(1);
        (handler.KeepAlivePingDelay + handler.KeepAlivePingTimeout + 2 * runtimeLooksEvery)
            .Should().BeLessThan(ApnsClient.AttemptTimeout);
        handler.ConnectTimeout.Should().BeLessThan(ApnsClient.AttemptTimeout);
    }

    [Fact]
    public async Task At_the_limit_the_team_that_was_quiet_the_longest_loses_its_connection()
    {
        using var client = NewClient(maxPools: 2);
        var second = MakeKey(OtherTeam, "KEY0000002");
        var third = MakeKey("TEAM000003", "KEY0000003");

        foreach (var key in new[] { Key, second, Key, third, Key })
            (await client.SendAsync(Push(key), CancellationToken.None)).Outcome.Should().Be(ApnsOutcome.Accepted);

        Apple.Connections.Should().Be(3, "the first team was busy later than the second one and kept its connection");
        await Eventually.UntilAsync("the second team's connection to close", () => Apple.OpenConnections == 2);
    }

    [Fact]
    public async Task A_team_that_waits_for_room_does_not_cut_off_the_push_that_holds_it()
    {
        using var client = NewClient(maxPools: 1);
        var other = MakeKey(OtherTeam, "KEY0000002");
        var held = new TaskCompletionSource<AppleAnswer?>();
        Apple.Answer = _ => held.Task;

        var first = client.SendAsync(Push(), CancellationToken.None);
        await ReceivedAsync(1);
        var second = client.SendAsync(Push(other), CancellationToken.None);
        await TriesAsync(2);
        held.SetResult(null);

        (await first).Outcome.Should().Be(ApnsOutcome.Accepted);
        (await second).Outcome.Should().Be(ApnsOutcome.Accepted);
        Apple.Received.Should().HaveCount(2, "neither push needed a second try");
    }

    [Fact]
    public async Task A_team_that_finds_no_room_gives_up_in_the_time_of_its_tries()
    {
        using var ends = new CancellationTokenSource();
        using var pools = new ApnsConnections(() => new HttpMessageInvoker(new Handler()), limit: 1);
        using var busy = await pools.RentAsync(Identity("a"), CancellationToken.None);

        var waiting = pools.RentAsync(Identity("b"), ends.Token);
        waiting.IsCompleted.Should().BeFalse();
        await ends.CancelAsync();

        await waiting.Awaiting(task => task).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_pool_closes_only_when_its_last_push_has_ended()
    {
        var made = new List<Handler>();
        using var pools = new ApnsConnections(() =>
        {
            made.Add(new Handler());
            return new HttpMessageInvoker(made[^1]);
        }, limit: 1);
        var one = await pools.RentAsync(Identity("a"), CancellationToken.None);
        var two = await pools.RentAsync(Identity("a"), CancellationToken.None);
        two.Invoker.Should().BeSameAs(one.Invoker);

        var other = pools.RentAsync(Identity("b"), CancellationToken.None);
        one.Dispose();
        other.IsCompleted.Should().BeFalse();
        made.Should().ContainSingle().Which.Disposed.Should().BeFalse("the second push still uses it");
        two.Dispose();

        using var third = await other.WaitAsync(Eventually.DefaultPatience);
        made.Should().HaveCount(2);
        made[0].Disposed.Should().BeTrue();
        made[1].Disposed.Should().BeFalse();
    }

    private static ConnectionIdentity Identity(string team) => new("host", new KeyIdentity(team, "key", "digest"));

    private sealed class Handler : HttpMessageHandler
    {
        public bool Disposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing) => Disposed = true;
    }
}
