using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.Wrapped.WrappedTherapyFixtures;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class WrappedTherapyCountsTests
{
    private static readonly long From = At(0, 0);
    private static readonly long To = At(60, 0);

    private static List<InsulinDose> ManualDoses(int count, double units = 2) =>
        [.. Enumerable.Range(0, count).Select(i => Manual(From + i * Hour, units))];

    [Fact]
    public void Decisions_count_manual_boluses_and_meals_with_entries_at_one_instant_counted_once()
    {
        var doses = ManualDoses(50).Append(Automatic(From + Minute, 0.5)).Append(Manual(To, 3));
        var carbs = new[] { Carbs(At(1, 8), 20), Carbs(At(1, 8), 15), Carbs(At(1, 13), 40), Carbs(At(2, 8), 0) };

        WrappedTherapyCounts.Decisions(doses, carbs, From, To).Should().Be(new WrappedDecisionsResult(50, 2));
    }

    [Fact]
    public void Decisions_need_fifty_manual_boluses() =>
        WrappedTherapyCounts.Decisions(ManualDoses(49), [], From, To).Should().BeNull();

    [Fact]
    public void The_carb_number_is_the_commonest_whole_gram_amount_the_smaller_on_a_tie()
    {
        var carbs = Enumerable.Range(0, 20).Select(i => Carbs(From + i * Hour, i % 2 == 0 ? 29.6 : 30))
            .Concat(Enumerable.Range(0, 20).Select(i => Carbs(At(5, 0) + i * Hour, 15)))
            .Concat(Enumerable.Range(0, 5).Select(i => Carbs(At(8, 0) + i * Hour, 15)))
            .Concat(Enumerable.Range(0, 25).Select(i => Carbs(At(10, 0) + i * Hour, 10)));

        var result = WrappedTherapyCounts.CarbNumber(carbs, From, To)!;

        (result.Grams, result.Times).Should().Be((10.0, 25), "10 g and 15 g come 25 times each, and 30 g (29.6 rounded) 20");
        result.Amounts.Should().HaveCount(70);
        result.Amounts.Take(2).Should().Equal(30, 30);
    }

    [Fact]
    public void A_carb_number_needs_twenty_entries_of_one_amount() =>
        WrappedTherapyCounts.CarbNumber(Enumerable.Range(0, 19).Select(i => Carbs(From + i * Hour, 30)), From, To).Should().BeNull();

    [Fact]
    public void The_amounts_are_capped_evenly_through_the_year()
    {
        var carbs = Enumerable.Range(0, 3000).Select(i => Carbs(From + i * 15 * Minute, i < 1500 ? 20 : 40));

        var amounts = WrappedTherapyCounts.CarbNumber(carbs, From, To)!.Amounts;

        amounts.Should().HaveCount(WrappedTherapyCounts.MaxHabitValues);
        amounts.Count(a => a == 20).Should().Be(750, "every other entry is kept");
    }

    [Fact]
    public void The_signature_bolus_rounds_to_the_pump_step_and_leaves_out_automatic_boluses()
    {
        var doses = Enumerable.Range(0, 20).Select(i => Manual(From + i * Hour, i % 2 == 0 ? 2.48 : 2.5))
            .Concat(Enumerable.Range(0, 30).Select(i => Automatic(At(3, 0) + i * Hour, 0.1)))
            .Concat(Enumerable.Range(0, 5).Select(i => Manual(At(5, 0) + i * Hour, 4)));

        var result = WrappedTherapyCounts.SignatureBolus(doses, From, To)!;

        (result.Units, result.Times).Should().Be((2.5, 20));
        result.Sizes.Should().HaveCount(25);
    }

    [Fact]
    public void A_signature_bolus_needs_twenty_of_one_size() =>
        WrappedTherapyCounts.SignatureBolus(Enumerable.Range(0, 30).Select(i => Manual(From + i * Hour, 1 + i * 0.5)), From, To)
            .Should().BeNull();

    [Fact]
    public void The_teacup_holds_every_unit_delivered_basal_boluses_and_injections()
    {
        var temps = new[] { Temp(From, From + 4 * Day, 1.0) };
        var boluses = new[] { ManualBolus(At(1, 8), 10), AutomaticBolus(At(1, 9), 2) };
        var insulin = WrappedInsulin.Build(temps, boluses, To);

        var result = WrappedTherapyCounts.Teacup(insulin, [Manual(At(2, 8), 20)], From, To);

        result.Should().Be(new WrappedTeacupResult(128, 1.3), "96 U of basal, 12 U of boluses and a 20 U injection is 128 U, 1.28 mL");
    }

    [Fact]
    public void A_teacup_needs_a_hundred_units()
    {
        var insulin = WrappedInsulin.Build([Temp(From, From + Day, 1.0)], [ManualBolus(At(0, 8), 10)], To);

        WrappedTherapyCounts.Teacup(insulin, [], From, To).Should().BeNull();
    }

    [Fact]
    public void A_suspension_between_two_temps_delivers_nothing()
    {
        var temps = new[] { Temp(From, From + 2 * Hour, 1.0), Temp(From + 4 * Hour, From + 6 * Hour, 1.0) };
        var boluses = new[] { ManualBolus(At(1, 8), 100) };
        var suspension = new StateSpan
        {
            Id = Guid.NewGuid().ToString(),
            Category = StateSpanCategory.PumpMode,
            State = nameof(PumpModeState.Suspended),
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(From + 2 * Hour).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(From + 4 * Hour).UtcDateTime,
        };

        var inferred = WrappedTherapyCounts.Teacup(WrappedInsulin.Build(temps, boluses, To), [], From, To);
        var suspended = WrappedTherapyCounts.Teacup(
            WrappedInsulin.Build(temps, boluses, To, PumpSuspensions.Of([suspension])), [], From, To);

        inferred!.Units.Should().Be(106, "the two hours between the temps run the rate they replaced");
        suspended!.Units.Should().Be(104, "a suspended pump delivers nothing between them");
    }

    [Fact]
    public void Shared_work_is_left_out_when_the_basal_is_not_fully_known_and_the_teacup_is_kept()
    {
        WrappedTherapyInputs Inputs(bool basalComplete) => new()
        {
            Zone = TimeZoneInfo.Utc,
            From = From,
            To = To,
            Boluses = [ManualBolus(At(1, 8), 100), AutomaticBolus(At(1, 2), 1), ManualBolus(At(1, 12), 2)],
            TempBasals = [Temp(From, From + 4 * Day, 1.0)],
            BasalComplete = basalComplete,
        };

        var known = WrappedTherapy.Calculate(Inputs(basalComplete: true));
        var unknown = WrappedTherapy.Calculate(Inputs(basalComplete: false));

        known.Teacup.Should().NotBeNull();
        known.SharedWork.Should().NotBeNull();
        unknown.Teacup.Should().NotBeNull();
        unknown.SharedWork.Should().BeNull();
    }

    private static WrappedTherapyResults OnTheSchedule(bool automaticBoluses, bool algorithmTemps)
    {
        List<Bolus> boluses = [ManualBolus(At(1, 8), 100), ManualBolus(At(1, 12), 2)];
        if (automaticBoluses)
            boluses.AddRange([AutomaticBolus(At(1, 2), 1), AutomaticBolus(At(1, 14), 0.5)]);
        List<TempBasal> temps = [Temp(From, From + 4 * Day, 1.0, origin: TempBasalOrigin.Scheduled)];
        if (algorithmTemps)
            temps.Add(Temp(At(1, 3), At(1, 4), 2.0));
        return WrappedTherapy.Calculate(new WrappedTherapyInputs
        {
            Zone = TimeZoneInfo.Utc,
            From = From,
            To = To,
            Boluses = boluses,
            TempBasals = temps,
        });
    }

    [Fact]
    public void Shared_work_is_left_out_when_the_loop_bolused_but_no_algorithm_temp_was_recorded_and_the_teacup_is_kept()
    {
        var result = OnTheSchedule(automaticBoluses: true, algorithmTemps: false);

        result.SharedWork.Should().BeNull("the temps the loop set were not copied, so the schedule did not run");
        result.Teacup.Should().NotBeNull("the teacup totals the insulin that is known");
    }

    [Fact]
    public void Totals_of_insulin_are_kept_when_the_loop_bolused_and_set_temps()
    {
        var result = OnTheSchedule(automaticBoluses: true, algorithmTemps: true);

        result.SharedWork.Should().NotBeNull();
        result.Teacup.Should().NotBeNull();
    }

    [Fact]
    public void The_teacup_is_kept_on_the_schedule_with_no_automatic_doses_and_no_temps()
    {
        var result = OnTheSchedule(automaticBoluses: false, algorithmTemps: false);

        result.Teacup.Should().Be(new WrappedTeacupResult(198, 2.0), "96 U of schedule and 102 U of boluses");
        result.SharedWork.Should().BeNull("no loop delivered anything");
    }

    [Fact]
    public void Habits_name_the_total_they_were_thinned_from()
    {
        var carbs = Enumerable.Range(0, 2_000).Select(i => Carbs(From + i * 10 * Minute, 20)).ToList();
        var doses = Enumerable.Range(0, 1_800).Select(i => Manual(From + i * 10 * Minute, 2)).ToList();

        var carbNumber = WrappedTherapyCounts.CarbNumber(carbs, From, To)!;
        var signature = WrappedTherapyCounts.SignatureBolus(doses, From, To)!;

        carbNumber.Amounts.Should().HaveCount(WrappedTherapyCounts.MaxHabitValues);
        carbNumber.Total.Should().Be(2_000);
        signature.Sizes.Should().HaveCount(WrappedTherapyCounts.MaxHabitValues);
        signature.Total.Should().Be(1_800);
    }
}
