using FluentAssertions;
using Nocturne.Widget.Contracts.Helpers;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests.Helpers;

[Trait("Category", "Unit")]
public class TimeAgoHelperTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(11 * 60_000, false)]
    [InlineData(12 * 60_000, false)]
    [InlineData(12 * 60_000 + 1, true)]
    [InlineData(25 * 60_000, true)]
    public void IsStaleMilliseconds_IsTruePastTwelveMinutes(long ageMilliseconds, bool stale)
    {
        TimeAgoHelper.IsStaleMilliseconds(ageMilliseconds).Should().Be(stale);
    }

    [Theory]
    [InlineData(11, false)]
    [InlineData(13, true)]
    public void IsStale_IsTruePastTwelveMinutes(int minutesAgo, bool stale)
    {
        TimeAgoHelper.IsStale(DateTimeOffset.UtcNow.AddMinutes(-minutesAgo)).Should().Be(stale);
    }
}
