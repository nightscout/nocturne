using Nocturne.API.Tests.TestDoubles;
using Nocturne.Alerts.Corpus;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Alerts;

public partial class SensorContextEnricherTests
{
    private const string RateOfZeroRule = """{"schema_version":2,"metric":"rate","operator":"<=","value":0}""";

    private static readonly AlertRuleSnapshot RateOfZero = MakeRule(AlertConditionType.TempBasal, RateOfZeroRule);

    private static TempBasal Temp(DateTime start, DateTime? end = null, double? rate = 1.2, string? device = null) =>
        new() { Id = Guid.NewGuid(), StartTimestamp = start, EndTimestamp = end, Rate = rate, Device = device };

    private Task<SensorContext> EnrichedAsync(AlertRuleSnapshot rule) =>
        BuildEnricher().EnrichAsync(BaseContext(), [rule], CancellationToken.None);

    [NativeTheory]
    [InlineData(25)]
    [InlineData(24 * 21)]
    public async Task A_temp_basal_left_open_past_its_longest_run_is_unknown_and_starts_no_alert(int hoursAgo)
    {
        var now = Now;
        PumpDeliveryStores.HoldTempBasals(_tempBasalRepository, Temp(now.AddHours(-hoursAgo), rate: 0));

        var enriched = await EnrichedAsync(RateOfZero);

        enriched.ActiveTempBasal.Should().BeNull();
        enriched.ActiveTempBasalUnknown.Should().BeTrue();
        var evaluation = await EvaluatedAsync(RateOfZero, enriched);
        evaluation.ConditionMet.Should().BeFalse();
        evaluation.ConditionUnknown.Should().BeTrue();
        evaluation.Transition.Type.Should().Be(ExcursionTransitionType.None);
    }

    [NativeFact]
    public async Task A_temp_basal_left_open_before_one_that_ended_is_no_temp_basal()
    {
        var now = Now;
        PumpDeliveryStores.HoldTempBasals(
            _tempBasalRepository,
            Temp(now.AddHours(-3), rate: 0),
            Temp(now.AddHours(-2), now.AddHours(-1), rate: 0));

        var enriched = await EnrichedAsync(RateOfZero);

        enriched.ActiveTempBasal.Should().BeNull();
        enriched.ActiveTempBasalUnknown.Should().BeFalse();
        var evaluation = await EvaluatedAsync(RateOfZero, enriched);
        evaluation.ConditionMet.Should().BeFalse();
        evaluation.ConditionUnknown.Should().BeFalse();
    }

    [NativeFact]
    public async Task A_suspension_the_pump_reports_only_as_its_mode_is_a_temp_basal_of_0_from_its_start()
    {
        var now = Now;
        SpansStored(PumpSpan("Suspended", now.AddMinutes(-20)));

        var enriched = await EnrichedAsync(RateOfZero);

        enriched.ActiveTempBasal!.Rate.Should().Be(0m);
        enriched.ActiveTempBasal.StartedAt.Should().Be(now.AddMinutes(-20));
        (await EvaluatedAsync(RateOfZero, enriched)).ConditionMet.Should().BeTrue();
    }

    [NativeTheory]
    [InlineData(AlertRuleOnUnknown.Met, true)]
    [InlineData(AlertRuleOnUnknown.NotMet, false)]
    public async Task An_unknown_temp_basal_follows_the_rules_setting_for_missing_data(string onUnknown, bool opens)
    {
        PumpDeliveryStores.HoldTempBasals(_tempBasalRepository, Temp(Now.AddMinutes(-10), rate: null));
        var rule = RateOfZero with { OnUnknown = onUnknown };

        var evaluation = await EvaluatedAsync(rule, await EnrichedAsync(rule));

        evaluation.ConditionUnknown.Should().BeTrue();
        evaluation.Transition.Type.Should().Be(
            opens ? ExcursionTransitionType.ExcursionOpened : ExcursionTransitionType.None);
    }

    [NativeFact]
    public async Task An_open_alert_is_held_while_the_temp_basal_is_unknown()
    {
        var engine = EngineAtNow(RateOfZero);
        var running = BaseContext() with { ActiveTempBasal = new TempBasalSnapshot(0m, 1m, Now.AddHours(-23)) };
        var opened = await engine.EvaluateRuleAsync(RateOfZero, running, new AlertEngineOptions(), CancellationToken.None);
        PumpDeliveryStores.HoldTempBasals(_tempBasalRepository, Temp(Now.AddHours(-25), rate: 0));

        var held = await engine.EvaluateRuleAsync(
            RateOfZero, await EnrichedAsync(RateOfZero), new AlertEngineOptions(), CancellationToken.None);

        opened.Transition.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        held.ConditionUnknown.Should().BeTrue();
        held.Transition.Type.Should().Be(ExcursionTransitionType.None);
    }

    /// <summary>The records of each case, by minutes before now, with a suspension the pump reports as its mode.</summary>
    public static TheoryData<string, (int Start, int? End, double Rate, string Device)[], int?> RunningBasals => new()
    {
        { "an open temp", [(30, null, 1.2, "loop")], null },
        { "an open temp a later one ended", [(60, null, 1.2, "loop"), (20, null, 0.4, "loop")], null },
        { "two devices", [(60, null, 1.2, "old-pump"), (20, null, 0.4, "new-pump")], null },
        { "a mirror's copy", [(30, null, 1.2, "loop"), (30, null, 1.2, "mirror")], null },
        { "a suspension after the temp", [(60, null, 1.2, "loop")], 10 },
        { "a suspension with no temp", [], 10 },
    };

    [Theory]
    [MemberData(nameof(RunningBasals))]
    public async Task The_engine_reads_the_rate_and_start_the_dashboard_shows(
        string because, (int Start, int? End, double Rate, string Device)[] temps, int? suspended)
    {
        var now = Now;
        PumpDeliveryStores.HoldTempBasals(
            _tempBasalRepository,
            [.. temps.Select(t => Temp(
                now.AddMinutes(-t.Start), t.End is { } end ? now.AddMinutes(-end) : null, t.Rate, t.Device))]);
        if (suspended is { } minutes)
        {
            SpansStored(PumpSpan("Suspended", now.AddMinutes(-minutes)));
        }

        var enriched = await EnrichedAsync(RateOfZero);
        var shown = await CurrentBasalOverTheStores().ReadAsync(now.ToMills(), CancellationToken.None);

        shown.Should().NotBeNull(because);
        enriched.ActiveTempBasal!.Rate.Should().Be(shown!.Rate.ToDecimal(), because);
        enriched.ActiveTempBasal.StartedAt.ToMills().Should().Be(shown.StartMills, because);
    }
}
