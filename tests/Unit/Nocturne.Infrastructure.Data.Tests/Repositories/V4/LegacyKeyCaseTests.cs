using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>The case rule of a table is that of its keys.</summary>
public class LegacyKeyCaseTests : ProfileDocumentCaseFixture
{
    [Theory]
    [InlineData(typeof(TherapySettingsEntity), true)]
    [InlineData(typeof(BasalScheduleEntity), true)]
    [InlineData(typeof(BGCheckEntity), false)]
    public void ARecordTableIsAProfileTableWhenItsRowsAreScopedToAProfileStore(Type entity, bool profile)
    {
        LegacyKeyCase.IsProfileTable(entity).Should().Be(profile);
        LegacyKeyCase.Stored(entity, Upper + ":Weekday-ABC").Should().Be(profile ? Uuid + ":Weekday-ABC" : Upper + ":Weekday-ABC");
    }

    [Fact]
    public void ACaseRuleIsThatOfItsTable()
    {
        LegacyKeyCase.Stored<TherapySettingsEntity>(Upper + ":Weekday-ABC").Should().Be(Uuid + ":Weekday-ABC");
        LegacyKeyCase.Stored<BGCheckEntity>(Upper + ":Weekday-ABC").Should().Be(Upper + ":Weekday-ABC");
        LegacyKeyCase.Stored<BGCheckEntity>(Upper).Should().Be(Uuid);

        LegacyKeyCase.LookupForms<TherapySettingsEntity>(Uuid + ":a").Should().Equal(Uuid + ":a", Upper + ":a");
        LegacyKeyCase.LookupForms<BGCheckEntity>(Uuid + ":a").Should().Equal(Uuid + ":a");
        LegacyKeyCase.LookupForms<TherapySettingsEntity>([Uuid + ":a", Upper + ":a"]).Should().Equal(Uuid + ":a", Upper + ":a");
        LegacyKeyCase.LookupForms<BGCheckEntity>([Uuid]).Should().Equal(Uuid, Upper);
        LegacyKeyCase.LookupForms<BGCheckEntity>([Uuid + ":a"]).Should().Equal(Uuid + ":a");
    }
}
