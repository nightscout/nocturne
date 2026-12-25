using Nocturne.API.Tests.TestDoubles;
using Nocturne.Alerts.Corpus;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>What the rules on insulin and carbs on board read when no record and no device says anything of them.</summary>
public partial class SensorContextEnricherTests
{
    private const string HighWithNoInsulin = """
        {
          "schema_version": 2,
          "operator": "and",
          "conditions": [
            { "type": "threshold", "threshold": { "operator": ">", "value": 250 } },
            { "type": "iob", "iob": { "operator": "<", "value": 0.5 } }
          ]
        }
        """;

    private const string LowWithNoCarbs = """
        {
          "schema_version": 2,
          "operator": "and",
          "conditions": [
            { "type": "threshold", "threshold": { "operator": "<", "value": 70 } },
            { "type": "not", "not": { "child": { "type": "cob", "cob": { "operator": ">=", "value": 5 } } } }
          ]
        }
        """;

    private void TheCalculatorsCount(IobResult iob, CobResult cob)
    {
        _iobCalculator
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(),
                It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(iob);
        _cobCalculator
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<bool>(),
                It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(cob);
    }

    private async Task<(SensorContext Context, bool Unknown, bool Met)> ReadAsync(string json, decimal glucose, bool replay)
    {
        var rule = MakeRule(AlertConditionType.Composite, json);
        var reading = BaseContext() with { LatestValue = glucose };
        var context = replay
            ? await BuildEnricher().EnrichAsOfAsync(reading, [rule], Now, CancellationToken.None)
            : await BuildEnricher().EnrichAsync(reading, [rule], CancellationToken.None);
        var read = await EvaluatedAsync(rule, context);
        return (context, read.ConditionUnknown, read.ConditionMet);
    }

    [NativeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_nothing_known_of_insulin_the_total_is_unknown_and_a_rule_on_it_waits(bool replay)
    {
        TheCalculatorsCount(new IobResult { Iob = 0 }, new CobResult { Cob = 0 });

        var (context, unknown, met) = await ReadAsync(HighWithNoInsulin, glucose: 260m, replay);

        context.IobUnits.Should().BeNull();
        unknown.Should().BeTrue();
        met.Should().BeFalse();
    }

    [NativeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_device_that_reports_no_insulin_on_board_is_a_known_zero(bool replay)
    {
        TheCalculatorsCount(new IobResult { Iob = 0, ReportedByDevice = true }, new CobResult { Cob = 0 });

        var (context, _, met) = await ReadAsync(HighWithNoInsulin, glucose: 260m, replay);

        context.IobUnits.Should().Be(0m);
        met.Should().BeTrue();
    }

    [NativeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_temp_basal_in_the_window_makes_the_calculated_zero_known(bool replay)
    {
        TheCalculatorsCount(new IobResult { Iob = 0 }, new CobResult { Cob = 0 });
        PumpDeliveryStores.HoldTempBasals(_tempBasalRepository, Temp(Now.AddMinutes(-60), Now.AddMinutes(-30)));

        var (context, _, met) = await ReadAsync(HighWithNoInsulin, glucose: 260m, replay);

        context.IobUnits.Should().Be(0m);
        met.Should().BeTrue();
    }

    [Fact]
    public async Task Insulin_from_before_the_window_that_still_acts_makes_the_total_known()
    {
        TheCalculatorsCount(new IobResult { Iob = 0.3, BolusIob = 0.3 }, new CobResult { Cob = 0 });

        var context = await BuildEnricher().EnrichAsync(
            BaseContext(), [MakeRule(AlertConditionType.Composite, HighWithNoInsulin)], CancellationToken.None);

        context.IobUnits.Should().Be(0.3m);
    }

    [NativeTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_no_carbs_on_record_the_total_is_zero_and_a_low_that_carbs_would_silence_fires(bool replay)
    {
        TheCalculatorsCount(new IobResult { Iob = 0 }, new CobResult { Cob = 0 });

        var (context, unknown, met) = await ReadAsync(LowWithNoCarbs, glucose: 60m, replay);

        context.CobGrams.Should().Be(0m);
        unknown.Should().BeFalse();
        met.Should().BeTrue();
    }
}
