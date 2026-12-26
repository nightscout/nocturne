using FluentAssertions;
using Nocturne.Connectors.Core.Services;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
///     The loop every connector retry path runs on: where the delays fall, and which decision buys
///     an attempt without one.
/// </summary>
public class ConnectorRetryLoopTests
{
    [Fact]
    public async Task RunAsync_RetryAfterDelay_DelaysBetweenAttemptsButNotAfterTheLast()
    {
        var delays = new RecordingRetryDelayStrategy();
        var announced = new List<int>();
        var spent = new List<int>();

        var result = await ConnectorRetryLoop.RunAsync<string>(
            (attempt, _) =>
            {
                spent.Add(attempt);
                return Task.FromResult(RetryStep<string>.RetryAfterDelay);
            },
            delays,
            maxAttempts: 3,
            _ => null,
            CancellationToken.None,
            announced.Add);

        result.Should().BeNull();
        spent.Should().Equal(0, 1, 2);
        delays.DelayedAttempts.Should().Equal([0, 1], "three attempts leave two gaps to delay in");
        announced.Should().Equal([0, 1], "the hook announces a delay, so it cannot fire after the last attempt");
    }

    [Fact]
    public async Task RunAsync_PassesItsTokenToTheDelayStrategy()
    {
        var delays = new RecordingRetryDelayStrategy();
        using var cts = new CancellationTokenSource();

        await ConnectorRetryLoop.RunAsync<string>(
            (_, _) => Task.FromResult(RetryStep<string>.RetryAfterDelay),
            delays,
            maxAttempts: 2,
            _ => null,
            cts.Token);

        delays.Tokens.Should().Equal([cts.Token],
            "the strategy sleeps with the loop's token, so a withdrawn run stops the sleep");
    }

    [Fact]
    public async Task RunAsync_RetryImmediatelyEveryTime_EndsAfterOneStepBeyondTheBudget()
    {
        var delays = new RecordingRetryDelayStrategy();
        var announced = new List<int>();
        var spent = new List<int>();

        var result = await ConnectorRetryLoop.RunAsync<string>(
            (attempt, _) =>
            {
                spent.Add(attempt);
                return Task.FromResult(RetryStep<string>.RetryImmediately);
            },
            delays,
            maxAttempts: 3,
            _ => null,
            CancellationToken.None,
            announced.Add);

        result.Should().BeNull();
        spent.Should().Equal([0, 1, 2, 3], "an immediate retry consumes an attempt, and the budget is extended once");
        delays.DelayedAttempts.Should().BeEmpty();
        announced.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task RunAsync_RetryImmediatelyOnTheLastAttempt_RunsTheStepOnceMore(int maxAttempts)
    {
        var delays = new RecordingRetryDelayStrategy();
        var budget = Math.Max(1, maxAttempts);

        var result = await ConnectorRetryLoop.RunAsync<string>(
            (attempt, _) => Task.FromResult(
                attempt < budget - 1 ? RetryStep<string>.RetryAfterDelay
                : attempt == budget - 1 ? RetryStep<string>.RetryImmediately
                : RetryStep<string>.Complete("repaired")),
            delays,
            maxAttempts,
            _ => null,
            CancellationToken.None);

        result.Should().Be("repaired");
        delays.DelayedAttempts.Should().Equal(Enumerable.Range(0, budget - 1));
    }

    [Fact]
    public async Task RunAsync_AFailureOfTheExtraAttempt_EndsTheRunWithoutADelay()
    {
        var delays = new RecordingRetryDelayStrategy();
        var steps = 0;

        var result = await ConnectorRetryLoop.RunAsync<string>(
            (_, _) => Task.FromResult(
                ++steps == 1 ? RetryStep<string>.RetryImmediately : RetryStep<string>.RetryAfterDelay),
            delays,
            maxAttempts: 1,
            _ => "exhausted",
            CancellationToken.None);

        result.Should().Be("exhausted");
        steps.Should().Be(2);
        delays.DelayedAttempts.Should().BeEmpty();
    }
}
