using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Extensions;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>Which failures of a schema change <see cref="LockRetry"/> tries again.</summary>
[Trait("Category", "Unit")]
public class LockRetryTests
{
    private static readonly LockRetry Fast = new(TimeSpan.FromSeconds(1), 2, TimeSpan.Zero);

    [Theory]
    [InlineData(PostgresErrorCodes.LockNotAvailable)]
    [InlineData(PostgresErrorCodes.DeadlockDetected)]
    public async Task ALockFailureIsTriedAgain_AlsoWhenItIsWrapped(string state)
    {
        var attempts = 0;

        var done = await Fast.RunAsync(_ => ++attempts == 1
                ? throw new InvalidOperationException("wrapped", Failure(state))
                : Task.FromResult(true),
            "The migrations", NullLogger.Instance, CancellationToken.None);

        done.Should().BeTrue();
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task ADeadlockOnEveryAttemptIsReported()
    {
        var run = () => Fast.RunAsync<bool>(_ => throw Failure(PostgresErrorCodes.DeadlockDetected),
            "The migrations", NullLogger.Instance, CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The migrations could not take a table lock in 2 attempts*");
    }

    [Fact]
    public async Task AnyOtherFailureIsThrownAtOnce()
    {
        var attempts = 0;
        var run = () => Fast.RunAsync<bool>(_ =>
        {
            attempts++;
            throw Failure(PostgresErrorCodes.UndefinedTable);
        }, "The migrations", NullLogger.Instance, CancellationToken.None);

        await run.Should().ThrowAsync<PostgresException>();
        attempts.Should().Be(1);
    }

    private static PostgresException Failure(string state) => new("failed", "ERROR", "ERROR", state);
}
