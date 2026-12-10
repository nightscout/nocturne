using Nocturne.API.Services.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// Every record table v3 serves as treatments moves the treatments <c>lastModified</c> stamp, so a
/// table added to <see cref="LegacyTreatmentTables"/> cannot change without a client being told.
/// </summary>
[Trait("Category", "Unit")]
public class LegacyTreatmentStampCoverageTests
{
    private static readonly V4RecordTable[] Served =
    [
        .. LegacyTreatmentTables.All
            .Select(legacy => legacy.Model)
            .Distinct()
            .Select(model => V4RecordTables.All.Single(table => table.Model == model)),
    ];

    [Fact]
    public void EveryTableServedAsTreatmentsIsInTheTreatmentsStamp()
    {
        var stamps = V4RecordTables.LastModified[ApplicationConstants.ApiRoutes.Native.Treatments];

        Served.Where(table => !stamps.Contains(table.LastModifiedAsync!)).Select(table => table.Entity.Name)
            .Should().BeEmpty();
    }
}
