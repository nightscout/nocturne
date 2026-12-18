using FluentAssertions;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// What a decomposed treatment's naming record says before the database is read: its data source, and
/// whether its served id needs a read.
/// </summary>
[Trait("Category", "Unit")]
public class LegacyTreatmentStoreNamingRecordTests
{
    private static readonly StateSpan Target = new()
    {
        OriginalId = "target",
        Category = StateSpanCategory.TemporaryTarget,
        Source = "span-source",
    };

    public static TheoryData<object[], string?, bool> Records => new()
    {
        { [new TempBasal { DataSource = "basal-source" }], "basal-source", false },
        { [new TempBasal { DataSource = null }, Target], null, false },
        { [Target], "span-source", true },
        { [Target, new Note { DataSource = "note-source" }], "span-source", true },
        { [new Bolus { DataSource = "bolus-source", CorrelationId = Guid.CreateVersion7() }], "bolus-source", false },
        { [new CarbIntake { DataSource = "carb-source", CorrelationId = Guid.CreateVersion7() }], "carb-source", true },
        { [new CarbIntake { DataSource = "carb-source" }], "carb-source", false },
        { [], null, false },
    };

    [Theory]
    [MemberData(nameof(Records))]
    public void TheNamingRecordGivesTheSourceAndWhetherItsIdIsRead(object[] records, string? source, bool needsRead)
    {
        var result = new DecompositionResult();
        result.CreatedRecords.AddRange(records);

        LegacyTreatmentStore.SourceOf(result).Should().Be(source);
        LegacyTreatmentStore.NeedsRead(result).Should().Be(needsRead);
    }
}
