using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests;

[Trait("Category", "Unit")]
public class ContainerStartTests
{
    private static readonly TimeSpan Brief = TimeSpan.FromMilliseconds(50);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_that_never_ends_fails_with_the_name_of_what_did_not_start(bool heedsTheToken)
    {
        var start = () => ContainerStart.WithinLimitAsync(
            "The clinic's database", ct => Task.Delay(Timeout.Infinite, heedsTheToken ? ct : CancellationToken.None), Brief);

        (await start.Should().ThrowAsync<TimeoutException>()).WithMessage("The clinic's database did not start within 0.1 s*");
    }

    [Fact]
    public async Task A_start_that_fails_in_time_keeps_its_own_failure()
    {
        var start = () => ContainerStart.WithinLimitAsync("The database", _ => throw new InvalidOperationException("no such image"));

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("no such image");
    }
}
