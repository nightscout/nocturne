using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A database name too long for a shared server's run prefix fails wherever it runs: CI adds no
/// prefix, so a name that fits there could otherwise be silently truncated, and collide, only on a
/// machine that shares a server.
/// </summary>
[Trait("Category", "Integration")]
public class SharedPostgresNameLengthTests
{
    [Fact]
    public async Task APrefixWithNoRoomForTheRunPrefix_Fails()
    {
        var create = () => SharedPostgres.CreateEmptyDatabaseAsync(new string('x', 50));

        (await create.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("Shorten the fixture's prefix");
    }

    [Fact]
    public async Task APrefixThatLeavesRoomForTheRunPrefix_GetsADatabase()
    {
        var created = await SharedPostgres.CreateEmptyDatabaseAsync(new string('x', 46));

        created.Name.Should().Contain(new string('x', 46));
    }
}
