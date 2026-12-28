using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

[Trait("Category", "Unit")]
public class ZoneCacheTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AnEmptyId_IsNoZone_AndIsNotWarnedOf(string? id)
    {
        var logger = new ListLogger();

        new ZoneCache(logger).Of(id).Should().BeNull();

        logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void AnIdThatNamesAZone_ResolvesToItOnce()
    {
        var cache = new ZoneCache();

        var zone = cache.Of("Australia/Sydney");

        zone.Should().NotBeNull();
        zone!.GetUtcOffset(new DateTime(2026, 6, 9, 3, 0, 0, DateTimeKind.Utc)).Should().Be(TimeSpan.FromHours(10));
        cache.Of("Australia/Sydney").Should().BeSameAs(zone);
    }

    [Fact]
    public void AnIdThatNamesNoZone_IsNoZone_AndWarnedOfOnceHoweverOftenItIsAsked()
    {
        var logger = new ListLogger();
        var cache = new ZoneCache(logger);

        cache.Of("Not/AZone").Should().BeNull();
        cache.Of("Not/AZone").Should().BeNull();

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("Not/AZone");
    }
}
