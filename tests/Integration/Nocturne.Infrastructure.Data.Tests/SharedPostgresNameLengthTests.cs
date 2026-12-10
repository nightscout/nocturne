using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A database name too long for a shared server's run prefix fails wherever it runs: CI adds no
/// prefix, so a name that fits there could otherwise be silently truncated, and collide, only on a
/// machine that shares a server.
/// </summary>
[Trait("Category", "Integration")]
public class SharedPostgresNameLengthTests(SharedPostgresNameLengthTests.Database database)
    : IClassFixture<SharedPostgresNameLengthTests.Database>
{
    private const int LongestPrefixThatFits = 46;

    /// <summary>A database whose prefix, with its sequence number, takes all the room there is.</summary>
    public sealed class Database : IAsyncLifetime
    {
        public TestDatabase Created { get; private set; } = null!;

        public async Task InitializeAsync() =>
            Created = await SharedPostgres.CreateEmptyDatabaseAsync(new string('x', LongestPrefixThatFits));

        public Task DisposeAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task APrefixWithNoRoomForTheRunPrefix_Fails()
    {
        var create = () => SharedPostgres.CreateEmptyDatabaseAsync(new string('x', 50));

        (await create.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("Shorten the fixture's prefix");
    }

    [Fact]
    public void APrefixThatLeavesRoomForTheRunPrefix_GetsADatabase() =>
        database.Created.Name.Should().Contain(new string('x', LongestPrefixThatFits));
}
