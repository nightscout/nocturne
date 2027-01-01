using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>The backfill walks profile tables in their own pass.</summary>
public class LegacyIdCaseBackfillProfileTests : ProfileDocumentCaseFixture
{
    [Fact]
    public void TheBackfillWalksTheProfileTablesInOnePassAndEveryOtherTableInTheOther()
    {
        var profile = LegacyIdCaseBackfill.Tables(_context, LegacyIdCaseScope.ProfileDocuments);
        var records = LegacyIdCaseBackfill.Tables(_context, LegacyIdCaseScope.Records);

        profile.Select(t => t.Name).Should().Equal(
            "basal_schedules", "carb_ratio_schedules", "sensitivity_schedules", "target_range_schedules", "therapy_settings");
        profile.Should().OnlyContain(t => t.Documents && t.Pattern == LegacyIdCase.DocumentKeyPattern);
        records.Should().OnlyContain(t => !t.Documents && t.Pattern != LegacyIdCase.DocumentKeyPattern);
        records.Select(t => t.Name).Should().NotContain(profile.Select(t => t.Name));
        records.Count.Should().Be(LegacyIdCaseBackfill.Tables(_context).Count - profile.Count);
    }

    [Fact]
    public void TheBackfillLowersAProfileTableByTheDocumentRuleAndEveryOtherByTheRecordRule()
    {
        var profile = LegacyIdCaseBackfill.Tables(_context, LegacyIdCaseScope.ProfileDocuments)[0];
        var record = LegacyIdCaseBackfill.Tables(_context, LegacyIdCaseScope.Records)[0];

        LegacyIdCaseBackfill.LoweredIn(record).Should().Be($"lower({record.Column})");
        LegacyIdCaseBackfill.LoweredIn(profile).Should().Be(LegacyIdCaseBackfill.DocumentKeyLowered(profile.Column));
    }

    [Fact]
    public void AScopeWalksTheOneTableListFromWhereAPositionNamesIt_SteppingOverTheTablesOfTheOtherScope()
    {
        var tables = LegacyIdCaseBackfill.Tables(_context);
        int Index(string name) => tables.FindIndex(t => t.Name == name);
        var (basal, therapy, glucose) = (Index("basal_schedules"), Index("therapy_settings"), Index("sensor_glucose"));
        var first = tables.FindIndex(basal, t => !t.Documents);

        LegacyIdCaseBackfill.FirstTableOf(tables, glucose, LegacyIdCaseScope.Records).Should().Be(glucose);
        LegacyIdCaseBackfill.FirstTableOf(tables, basal, LegacyIdCaseScope.Records).Should().Be(first);
        LegacyIdCaseBackfill.FirstTableOf(tables, Index("sensitivity_schedules"), LegacyIdCaseScope.Records).Should().Be(glucose);
        LegacyIdCaseBackfill.FirstTableOf(tables, therapy, LegacyIdCaseScope.Records).Should().Be(therapy + 1);
        LegacyIdCaseBackfill.FirstTableOf(tables, 0, LegacyIdCaseScope.ProfileDocuments).Should().Be(basal);
        LegacyIdCaseBackfill.FirstTableOf(tables, glucose, LegacyIdCaseScope.ProfileDocuments).Should().Be(Index("target_range_schedules"));
        LegacyIdCaseBackfill.FirstTableOf(tables, therapy + 1, LegacyIdCaseScope.ProfileDocuments).Should().Be(tables.Count);
        LegacyIdCaseBackfill.FirstTableOf(tables, tables.Count, LegacyIdCaseScope.Records).Should().Be(tables.Count);
    }

    [Fact]
    public void AKeysetBelongsToTheTableItWasSavedIn_AndAnyOtherTableStartsAtItsFirstRow()
    {
        var saved = new TableWalkPosition(3, new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), Guid.Parse("0192f3a4-5b6c-7d8e-9fa0-b1c2d3e4f5a6"));

        LegacyIdCaseBackfill.ResumeAt(saved, 3).Should().Be(saved);
        LegacyIdCaseBackfill.ResumeAt(saved, 7).Should().Be(TableWalkPosition.Start with { Table = 7 });
    }

    [Fact]
    public void ATimeWithNoRow_HoldsForTheTableTheWalkStepsTo()
    {
        var since = TableWalkPosition.Start with { At = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc) };

        LegacyIdCaseBackfill.ResumeAt(since, 7).Should().Be(since with { Table = 7 });
    }
}
