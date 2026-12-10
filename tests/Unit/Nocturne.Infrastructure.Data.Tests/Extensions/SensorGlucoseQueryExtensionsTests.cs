using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>Each query form selects exactly the readings its <see cref="SensorGlucoseQualityRules"/> rule keeps.</summary>
[Trait("Category", "Unit")]
public class SensorGlucoseQueryExtensionsTests
{
    private static readonly SensorGlucoseEntity[] Rows =
    [
        .. new string?[] { null, "Valid", "Uncertain", "Invalid", "unknown" }
            .SelectMany(quality => new[] { -1d, 0d, 39d, 120d }
                .Select(mgdl => new SensorGlucoseEntity { Id = Guid.NewGuid(), Mgdl = mgdl, Quality = quality })),
    ];

    public static TheoryData<string> Rules => ["trusted", "counted", "usable"];

    [Theory]
    [MemberData(nameof(Rules))]
    public void TheQueryForm_KeepsTheRowsTheModelRuleKeeps(string rule)
    {
        var (query, model) = rule switch
        {
            "trusted" => (Rows.AsQueryable().Trusted(), (Func<SensorGlucose, bool>)(r => r.IsTrusted())),
            "counted" => (Rows.AsQueryable().CountedInStatistics(StatisticsExclusions.Over(Array.Empty<StateSpanEntity>().AsQueryable())), r => r.CountsInStatistics()),
            _ => (Rows.AsQueryable().WithUsableValue(), r => r.HasUsableValue()),
        };

        query.Select(e => e.Id).Should().BeEquivalentTo(
            Rows.Where(e => model(SensorGlucoseMapper.ToDomainModel(e))).Select(e => e.Id));
    }
}
