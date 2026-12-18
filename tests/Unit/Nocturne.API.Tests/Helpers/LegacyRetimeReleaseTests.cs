using FluentAssertions;
using Nocturne.API.Helpers;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Helpers;

[Trait("Category", "Unit")]
public class LegacyRetimeReleaseTests
{
    private const string January = "2026-01-01T00:00:00.000Z";
    private static readonly long JanuaryMills = DateTimeOffset.Parse(January).ToUnixTimeMilliseconds();

    [Fact]
    public void AReleasedEntryIsDatedByItsDateWhenAChangeSetsIt()
    {
        var entry = new Entry { Mills = 1000 };

        LegacyRetime.Release(entry);
        entry.DateMills = JanuaryMills;

        entry.Mills.Should().Be(JanuaryMills);
    }

    [Fact]
    public void AReleasedEntryKeepsItsStoredTimeWhenAChangeSetsNoDate()
    {
        var entry = new Entry { Mills = 1000 };

        LegacyRetime.Release(entry);

        entry.Mills.Should().Be(1000);
        entry.DateMills.Should().Be(1000);
    }

    [Fact]
    public void AReleasedDeviceStatusHoldsNoStoredTimeAndKeepsItsCreatedAt()
    {
        var status = new DeviceStatus { Mills = 1000, CreatedAt = January };

        LegacyRetime.Release(status);

        status.Mills.Should().Be(0);
        status.CreatedAt.Should().Be(January);
    }
}
