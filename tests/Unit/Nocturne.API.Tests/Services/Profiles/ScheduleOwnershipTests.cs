using FluentAssertions;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

[Trait("Category", "Unit")]
public class ScheduleOwnershipTests
{
    private static readonly Guid Correlation = Guid.NewGuid();

    private static TherapySettings Settings(string store, Guid? correlation, string? legacyId = null) =>
        new() { ProfileName = store, CorrelationId = correlation, LegacyId = legacyId };

    private static BasalSchedule Schedule(string store, Guid? correlation, string? legacyId = null) =>
        new() { ProfileName = store, CorrelationId = correlation, LegacyId = legacyId };

    [Fact]
    public void ACorrelatedSettingsRecordPairsWithTheScheduleOfItsCorrelationAndStore()
    {
        ScheduleOwnership.Pairs(Settings("Day", Correlation), Schedule("Day", Correlation)).Should().BeTrue();
    }

    [Fact]
    public void ACorrelatedSettingsRecordDoesNotPairWithAnotherCorrelationOrAnotherStore()
    {
        var settings = Settings("Day", Correlation);

        ScheduleOwnership.Pairs(settings, Schedule("Day", Guid.NewGuid())).Should().BeFalse();
        ScheduleOwnership.Pairs(settings, Schedule("Night", Correlation)).Should().BeFalse();
        ScheduleOwnership.Pairs(settings, Schedule("Day", null)).Should().BeFalse();
    }

    [Fact]
    public void ASettingsRecordWithoutACorrelationPairsWithAnyScheduleOfItsStoreName()
    {
        var settings = Settings("Day", null);

        ScheduleOwnership.Pairs(settings, Schedule("Day", Correlation)).Should().BeTrue();
        ScheduleOwnership.Pairs(settings, Schedule("Day", null)).Should().BeTrue();
        ScheduleOwnership.Pairs(settings, Schedule("Night", null)).Should().BeFalse();
    }

    [Fact]
    public void ASettingsRecordPairsWithTheScheduleOfItsLegacyIdAndStore_WhenTheCorrelationDoesNotReachIt()
    {
        var settings = Settings("Day", Correlation, "doc:Day");

        ScheduleOwnership.Pairs(settings, Schedule("Day", Guid.NewGuid(), "doc:Day")).Should().BeTrue();
        ScheduleOwnership.Pairs(settings, Schedule("Day", Guid.NewGuid(), "other:Day")).Should().BeFalse();
        ScheduleOwnership.Pairs(settings, Schedule("Night", Guid.NewGuid(), "doc:Day")).Should().BeFalse();
    }

    [Fact]
    public void ALegacyIdPairsOnlyWhenItIsHeld()
    {
        ScheduleOwnership.PairsByLegacyId(Settings("Day", Correlation, null), Schedule("Day", Guid.NewGuid(), null))
            .Should().BeFalse();
        ScheduleOwnership.PairsByLegacyId(Settings("Day", Correlation, ""), Schedule("Day", Guid.NewGuid(), ""))
            .Should().BeFalse();
    }
}
