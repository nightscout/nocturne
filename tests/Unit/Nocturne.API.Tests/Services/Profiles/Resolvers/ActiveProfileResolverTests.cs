using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

/// <summary>Which stored profile and which switch each stretch of a range is read under.</summary>
public class ActiveProfileResolverTests
{
    private const long Hour = 3_600_000;

    /// <summary>2024-01-15T12:00:00Z.</summary>
    private const long T0 = 1_705_320_000_000;

    [Fact]
    public async Task ARange_IsTheSwitchWhileItRuns_AndTheDefaultProfileBeforeAndAfterIt()
    {
        var resolver = Resolver([Document("a", -1, "Default"), Document("a", -1, "Weekend")], Segment(2, 4, "Weekend", 120));

        (await SpansAsync(resolver, 0, 10)).Should().Equal(
            ("Default", 0, 2, null), ("Weekend", 2, 4, 120.0), ("Default", 4, 10, null));
    }

    [Fact]
    public async Task ASwitchThatRunsPastBothEndsOfTheRange_CoversOnlyTheRange()
    {
        var resolver = Resolver([Document("a", -9, "Default"), Document("a", -9, "Weekend")], Segment(-5, 20, "Weekend", 120));

        (await SpansAsync(resolver, 0, 10)).Should().Equal(("Weekend", 0, 10, 120.0));
    }

    [Fact]
    public async Task AProfileUploadThatChangesTheProfileRead_CutsTheStretch_AndOneThatDoesNotLeavesItWhole()
    {
        // The document of hour 3 keeps "Weekend"; the one of hour 6 drops it, so the switch reads its default.
        var resolver = Resolver(
            [Document("a", -1, "Weekend"), Document("b", 3, "Weekend"), Document("c", 6, "Night")], Segment(0, 10, "Weekend", 120));

        (await SpansAsync(resolver, 0, 10)).Should().Equal(("Weekend", 0, 6, 120.0), ("Night", 6, 10, 120.0));
    }

    [Theory]
    [InlineData(ProfileScheduleSource.CustomizedSnapshot, 120.0)]
    [InlineData(ProfileScheduleSource.BaseSnapshot, null)]
    public async Task ASwitchWhoseSchedulesHaveItsPercentageApplied_GivesItApart_SoItIsNotAppliedTwice(
        ProfileScheduleSource source, double? applied)
    {
        var activation = new ProfileActivation { BaseProfileName = "Weekend", Percentage = 120 };
        var schedules = new ProfileActivationSnapshot();
        var scaling = applied is null ? CircadianAdjustment.Of(activation) : null;
        var resolver = Resolver([], new ResolvedProfileSegment(
            At(0), At(10), new ResolvedProfileActivation(activation, "Weekend", source, schedules, scaling)));

        var span = (await resolver.GetProfileSpansForRangeAsync(At(0), At(10))).Should().ContainSingle().Which;

        span.Schedules.Should().BeSameAs(schedules);
        (span.AppliedAdjustment?.Percentage).Should().Be(applied);
        span.Adjustment.Should().Be(scaling);
    }

    [Fact]
    public async Task ARangeOfNoLength_IsReadAtItsStart()
    {
        var spans = await Resolver([Document("a", -1, "Default")]).GetProfileSpansForRangeAsync(At(0), At(0));

        spans.Should().ContainSingle().Which.ProfileName.Should().Be("Default");
        spans[0].StartMills.Should().Be(At(0));
    }

    private static async Task<IEnumerable<(string, long, long, double?)>> SpansAsync(ActiveProfileResolver resolver, int from, int to) =>
        (await resolver.GetProfileSpansForRangeAsync(At(from), At(to))).Select(s =>
            (s.ProfileName, (s.StartMills - T0) / Hour, (s.EndMills!.Value - T0) / Hour, s.Adjustment?.Percentage));

    private static ActiveProfileResolver Resolver(ProfileStoreRow[] documents, params ResolvedProfileSegment[] segments)
    {
        var activations = new Mock<IProfileActivationResolver>();
        activations
            .Setup(a => a.GetRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(segments.ToAsyncEnumerable());
        var settings = new Mock<ITherapySettingsRepository>();
        settings.Setup(s => s.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync(documents);
        return new ActiveProfileResolver(
            activations.Object, Mock.Of<IProfileActivationRepository>(), new ProfileStoreTimelineSource(settings.Object));
    }

    private static ResolvedProfileSegment Segment(int from, int to, string profile, int percentage)
    {
        var activation = new ProfileActivation { BaseProfileName = profile, Percentage = percentage };
        return new ResolvedProfileSegment(At(from), At(to), new ResolvedProfileActivation(
            activation, profile, ProfileScheduleSource.ProfileStore, null, CircadianAdjustment.Of(activation)));
    }

    private static ProfileStoreRow Document(string id, int hour, string store) =>
        new(id, true, store, DateTimeOffset.FromUnixTimeMilliseconds(At(hour)).UtcDateTime, IsDefault: false);

    private static long At(int hour) => T0 + hour * Hour;
}
