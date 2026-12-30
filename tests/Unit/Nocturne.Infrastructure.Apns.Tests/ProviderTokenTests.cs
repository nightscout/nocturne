using FluentAssertions;
using Nocturne.Tests.Shared.Apns;
using Xunit;

namespace Nocturne.Infrastructure.Apns.Tests;

[Trait("Category", "Unit")]
public class ProviderTokenTests : AppleTest
{
    [Fact]
    public async Task A_signed_token_serves_fifty_minutes_and_then_a_new_one_comes()
    {
        await SendAsync();
        Clock.Advance(TimeSpan.FromMinutes(50) - TimeSpan.FromSeconds(1));
        await SendAsync();
        Clock.Advance(TimeSpan.FromSeconds(1));
        var last = await SendAsync();

        last.Outcome.Should().Be(ApnsOutcome.Accepted);
        var tokens = Apple.Received.Select(Jwt).ToList();
        tokens[1].Should().Be(tokens[0]);
        tokens[2].Should().NotBe(tokens[0]);
    }

    [Fact]
    public async Task Pushes_at_the_same_moment_carry_one_token_also_when_it_is_new()
    {
        await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Task.Run(() => SendAsync())));

        Apple.Received.Should().HaveCount(30);
        Apple.Received.Select(Jwt).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task Both_environments_carry_the_same_token()
    {
        await SendAsync();
        await SendAsync(Push() with { Environment = ApnsEnvironment.Sandbox });

        Apple.Received.Select(Jwt).Distinct().Should().ContainSingle();
    }

    [Theory]
    [InlineData(1199, false)]
    [InlineData(1200, true)]
    public async Task After_a_403_a_new_token_comes_only_when_the_old_one_is_twenty_minutes_old(int age, bool renewed)
    {
        await SendAsync();
        Clock.Advance(TimeSpan.FromSeconds(age));
        Apple.Answer = _ => Task.FromResult<AppleAnswer?>(AppleAnswer.Refusal(403, "ExpiredProviderToken"));
        (await SendAsync()).Reason.Should().Be("ExpiredProviderToken");
        Apple.Answer = null;

        (await SendAsync()).Outcome.Should().Be(ApnsOutcome.Accepted);

        Apple.Received.Should().HaveCount(3, "a refusal is not tried again");
        (Jwt(Apple.Received[2]) != Jwt(Apple.Received[0])).Should().Be(renewed);
    }

    [Fact]
    public async Task Another_refusal_than_a_403_keeps_the_token()
    {
        await SendAsync();
        Clock.Advance(TimeSpan.FromMinutes(30));
        Apple.Answer = _ => Task.FromResult<AppleAnswer?>(AppleAnswer.Refusal(429, "TooManyRequests"));
        await SendAsync();

        await SendAsync();

        Apple.Received.Select(Jwt).Distinct().Should().ContainSingle();
    }

    [Fact]
    public void A_late_403_does_not_throw_away_the_token_that_came_after_it()
    {
        var tokens = new ProviderTokens(Clock, limit: 8);
        var identity = KeyIdentity.Of(Key);
        var old = tokens.For(identity, Key)!;
        Clock.Advance(TimeSpan.FromMinutes(50));
        var next = tokens.For(identity, Key)!;
        Clock.Advance(TimeSpan.FromMinutes(20));

        tokens.Refused(identity, old);

        tokens.For(identity, Key).Should().BeSameAs(next);
    }

    [Fact]
    public void A_clock_that_is_set_back_does_not_make_an_old_token_young()
    {
        var clock = new JumpingClock(Clock);
        var tokens = new ProviderTokens(clock, limit: 8);
        var identity = KeyIdentity.Of(Key);
        var old = tokens.For(identity, Key);
        clock.Offset = TimeSpan.FromHours(-5);
        Clock.Advance(TimeSpan.FromMinutes(50));

        tokens.For(identity, Key).Should().NotBeSameAs(old);
    }

    [Fact]
    public void A_machine_that_slept_does_not_make_an_old_token_young()
    {
        var clock = new JumpingClock(Clock);
        var tokens = new ProviderTokens(clock, limit: 8);
        var identity = KeyIdentity.Of(Key);
        var old = tokens.For(identity, Key);
        clock.Offset = TimeSpan.FromMinutes(50);

        tokens.For(identity, Key).Should().NotBeSameAs(old);
    }

    [Fact]
    public void At_the_limit_only_the_oldest_token_goes()
    {
        var tokens = new ProviderTokens(Clock, limit: 2);
        ApnsKey[] keys = [Key, MakeKey(OtherTeam, "KEY0000002"), MakeKey("TEAM000003", "KEY0000003")];
        var made = keys.Select(key =>
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            return tokens.For(KeyIdentity.Of(key), key);
        }).ToList();

        tokens.For(KeyIdentity.Of(keys[1]), keys[1]).Should().BeSameAs(made[1]);
        tokens.For(KeyIdentity.Of(keys[2]), keys[2]).Should().BeSameAs(made[2]);
        tokens.For(KeyIdentity.Of(keys[0]), keys[0]).Should().NotBeSameAs(made[0]);
    }

    /// <summary>A clock whose time of day jumps, while the elapsed time goes on.</summary>
    private sealed class JumpingClock(TimeProvider inner) : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + Offset;

        public override long GetTimestamp() => inner.GetTimestamp();
    }
}
