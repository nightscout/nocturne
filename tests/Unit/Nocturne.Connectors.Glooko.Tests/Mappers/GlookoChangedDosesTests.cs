using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// Which stored rows a bolus with another amount replaces. Every case that more than one story can explain names
/// none, so both rows stay.
/// </summary>
/// <remarks>The rows are what an earlier answer mapped to, so their ids are the ones a sync stored.</remarks>
[Trait("Category", "Unit")]
public class GlookoChangedDosesTests
{
    private static readonly DateTime Noon = new(2026, 7, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly (DateTime, DateTime) Day = (Noon.AddHours(-12), Noon.AddHours(12));

    private readonly GlookoV4TreatmentMapper _mapper = new(
        "glooko-connector", OneZoneGlookoTime.Unzoned(), NullLogger.Instance);

    /// <summary>A bolus as Glooko sends it, some minutes after noon.</summary>
    private sealed record Sent(double? Units, double Carbs = 30, int Minute = 0, bool Automatic = false, double? Programmed = null);

    private sealed record Answer(IReadOnlyList<GlookoDose> Doses, List<Bolus> Boluses, List<CarbIntake> Carbs);

    private static GlookoV3BolusDataPoint Point(Sent sent) => new()
    {
        X = new DateTimeOffset(Noon.AddMinutes(sent.Minute)).ToUnixTimeSeconds(),
        Data = new GlookoV3BolusData
        {
            DeliveredUnits = sent.Units,
            ProgrammedUnits = sent.Programmed,
            CarbsInput = sent.Carbs,
        },
    };

    private static GlookoBolus Record(Sent sent)
    {
        var at = Noon.AddMinutes(sent.Minute).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        return new GlookoBolus
        {
            Timestamp = at,
            PumpTimestamp = at,
            InsulinDelivered = sent.Units,
            CarbsInput = sent.Carbs,
        };
    }

    private Answer Read(bool v3, params Sent[] sent)
    {
        if (!v3)
        {
            var batch = new GlookoBatchData { NormalBoluses = [.. sent.Select(Record)] };
            var mapped = _mapper.MapBatchData(batch);
            return new Answer(_mapper.Doses(batch), mapped.boluses, mapped.carbs);
        }

        var graph = new GlookoV3GraphResponse
        {
            Series = new GlookoV3Series
            {
                DeliveredBolus = [.. sent.Where(bolus => !bolus.Automatic).Select(Point)],
                AutomaticBolus = [.. sent.Where(bolus => bolus.Automatic).Select(Point)],
                InjectionBolus = [],
            },
        };
        var graphed = _mapper.MapV3Boluses(graph);
        return new Answer(_mapper.Doses(graph), graphed.boluses, graphed.carbs);
    }

    private static GlookoDoseChanges Find(
        Answer now, Answer stored, (DateTime, DateTime)? window = null, bool writesBoluses = true) =>
        GlookoChangedDoses.Find(
            now.Doses, window ?? Day, writesBoluses, now.Boluses, now.Carbs, stored.Boluses, stored.Carbs);

    private static void ShouldChangeNothing(Answer now, Answer stored, (DateTime, DateTime)? window = null)
    {
        var (boluses, carbs, _) = Find(now, stored, window);
        boluses.Should().BeEmpty();
        carbs.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_changed_amount_replaces_the_one_row_of_its_bolus_and_the_row_of_its_carbs(bool v3)
    {
        var stored = Read(v3, new Sent(6), new Sent(2, Minute: 5));
        var now = Read(v3, new Sent(1.5), new Sent(2, Minute: 5));

        var (boluses, carbs, _) = Find(now, stored);

        var bolus = boluses.Should().ContainSingle().Subject;
        bolus.StoredKeys.Should().Equal(stored.Boluses[0].LegacyId!);
        bolus.StoredAmount.Should().Be(6);
        bolus.Record.Should().BeSameAs(now.Boluses[0]);
        var intake = carbs.Should().ContainSingle().Subject;
        intake.StoredKeys.Should().Equal(stored.Carbs[0].LegacyId!);
        intake.StoredAmount.Should().Be(30);
        intake.Record.Should().BeSameAs(now.Carbs[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_changed_bolus_of_two_at_one_time_replaces_its_own_row(bool v3)
    {
        var stored = Read(v3, new Sent(2), new Sent(3));

        var changed = Find(Read(v3, new Sent(2), new Sent(5)), stored).Boluses.Should().ContainSingle().Subject;

        changed.StoredKeys.Should().Equal(stored.Boluses[1].LegacyId!);
        changed.Record.Insulin.Should().Be(5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Two_boluses_at_one_time_that_both_changed_keep_both_rows(bool v3) =>
        ShouldChangeNothing(Read(v3, new Sent(4), new Sent(5)), Read(v3, new Sent(2), new Sent(3)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_second_bolus_that_arrives_late_at_the_time_of_a_stored_one_is_a_new_bolus(bool v3) =>
        ShouldChangeNothing(Read(v3, new Sent(2), new Sent(3)), Read(v3, new Sent(2)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Two_new_boluses_where_one_is_stored_do_not_say_which_of_them_it_is(bool v3) =>
        ShouldChangeNothing(Read(v3, new Sent(3), new Sent(4)), Read(v3, new Sent(2)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_new_bolus_where_two_are_stored_does_not_say_which_of_them_changed(bool v3) =>
        ShouldChangeNothing(Read(v3, new Sent(4)), Read(v3, new Sent(2), new Sent(3)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_bolus_with_other_carbs_as_well_is_not_taken_for_the_stored_one(bool v3) =>
        ShouldChangeNothing(Read(v3, new Sent(3, Carbs: 40)), Read(v3, new Sent(2, Carbs: 30)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_bolus_at_another_time_is_not_taken_for_the_stored_one(bool v3) =>
        ShouldChangeNothing(Read(v3, new Sent(3, Minute: 1)), Read(v3, new Sent(2)));

    [Fact]
    public void An_automatic_bolus_is_not_taken_for_one_the_person_gave() =>
        ShouldChangeNothing(
            Read(v3: true, new Sent(3, Carbs: 0, Automatic: true)), Read(v3: true, new Sent(2, Carbs: 0)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_row_whose_amount_a_person_changed_stays(bool v3)
    {
        var stored = Read(v3, new Sent(2));
        stored.Boluses[0].Insulin = 9;

        ShouldChangeNothing(Read(v3, new Sent(3)), stored);
    }

    /// <summary>The new dose can be the edited one, so writing it onto the other row would lose a dose.</summary>
    [Theory]
    [InlineData(false, 30)]
    [InlineData(false, 45)]
    [InlineData(true, 30)]
    [InlineData(true, 45)]
    public void A_row_whose_amount_a_person_changed_makes_every_row_of_its_time_doubtful(bool v3, double itsCarbs)
    {
        var stored = Read(v3, new Sent(2, Carbs: itsCarbs), new Sent(5));
        stored.Boluses[0].Insulin = 9;

        ShouldChangeNothing(Read(v3, new Sent(3)), stored);
    }

    /// <summary>Extended boluses come in a feed of their own, so no answer holds one.</summary>
    [Fact]
    public void An_extended_bolus_of_the_same_time_does_not_stop_the_change()
    {
        var stored = Read(v3: false, new Sent(2));
        stored.Boluses.Add(new Bolus
        {
            Timestamp = Noon,
            Insulin = 4,
            BolusType = BolusType.Square,
            LegacyId = "glooko_extended_bolus_1",
            SyncIdentifier = "glooko_extended_bolus_1",
        });

        Find(Read(v3: false, new Sent(3)), stored).Boluses.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Boluses_of_one_time_with_other_carbs_change_apart(bool v3)
    {
        var stored = Read(v3, new Sent(2), new Sent(5, Carbs: 0));

        Find(Read(v3, new Sent(3), new Sent(6, Carbs: 0)), stored).Boluses
            .Select(change => (change.StoredAmount, change.Record.Insulin))
            .Should().BeEquivalentTo(new[] { (2d, 3d), (5d, 6d) });
    }

    [Theory]
    [InlineData(false, 0, 1)]
    [InlineData(false, -1, 0)]
    [InlineData(true, 0, 1)]
    [InlineData(true, -1, 0)]
    public void A_bolus_on_the_edge_of_what_the_answer_holds_is_left_alone(bool v3, int fromHour, int toHour) =>
        ShouldChangeNothing(
            Read(v3, new Sent(3)), Read(v3, new Sent(2)), (Noon.AddHours(fromHour), Noon.AddHours(toHour)));

    /// <summary>The zone the row was read in was corrected, so its time is not the one the bolus maps to now.</summary>
    [Theory]
    [InlineData(-14)]
    [InlineData(12)]
    public void A_row_at_the_hour_of_another_zone_is_found(int hours)
    {
        var stored = Read(v3: false, new Sent(2));
        stored.Boluses[0].Timestamp = stored.Carbs[0].Timestamp = Noon.AddHours(hours);

        var (boluses, carbs, _) = Find(Read(v3: false, new Sent(3)), stored);

        boluses.Should().ContainSingle();
        carbs.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_row_stored_with_a_legacy_id_only_is_found_by_it(bool v3)
    {
        var stored = Read(v3, new Sent(2));
        stored.Boluses[0].SyncIdentifier = null;
        stored.Carbs[0].SyncIdentifier = null;

        var (boluses, carbs, _) = Find(Read(v3, new Sent(3)), stored);

        boluses.Should().ContainSingle().Which.StoredKeys.Should().Equal(stored.Boluses[0].LegacyId!);
        carbs.Should().ContainSingle().Which.StoredKeys.Should().Equal(stored.Carbs[0].LegacyId!);
    }

    /// <summary>Only the carbs were stored, under an id with the amount that stood in for the unknown one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Carbs_stored_while_the_dose_was_unknown_follow_the_bolus_once_it_is_known(bool v3)
    {
        var stored = Read(v3, new Sent(null, Programmed: 6));
        stored.Boluses.Should().BeEmpty();

        var (boluses, carbs, _) = Find(Read(v3, new Sent(1.5, Programmed: 6)), stored);

        boluses.Should().BeEmpty();
        carbs.Should().ContainSingle().Which.StoredKeys.Should().Equal(stored.Carbs[0].LegacyId!);
    }

    /// <summary>
    /// No record exists to write onto the stored bolus, so its row keeps its id. The carbs take the new one: a later
    /// answer that proves nothing is published too, and would store them again.
    /// </summary>
    [Theory]
    [InlineData(false, 0d)]
    [InlineData(true, 0d)]
    [InlineData(false, null)]
    [InlineData(true, null)]
    public void A_dose_that_changed_to_nothing_or_is_unknown_changes_the_carbs_alone(bool v3, double? units)
    {
        var stored = Read(v3, new Sent(2, Programmed: 6));
        var now = Read(v3, new Sent(units, Programmed: 6));

        var (boluses, carbs, _) = Find(now, stored);

        boluses.Should().BeEmpty();
        var change = carbs.Should().ContainSingle().Subject;
        change.StoredKeys.Should().Equal(stored.Carbs[0].SyncIdentifier!);
        change.Record.Should().BeSameAs(now.Carbs[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_run_that_stores_no_boluses_changes_the_carbs_alone(bool v3)
    {
        var (boluses, carbs, _) = Find(Read(v3, new Sent(1.5)), Read(v3, new Sent(6)), writesBoluses: false);

        boluses.Should().BeEmpty();
        carbs.Should().ContainSingle();
    }

    /// <summary>With no bolus row to give the old amount, the time and the value name the carbs row.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Carbs_with_no_stored_bolus_are_found_by_their_time_and_value(bool v3, bool writesBoluses)
    {
        var stored = Read(v3, new Sent(6));
        stored.Boluses.Clear();

        Find(Read(v3, new Sent(1.5)), stored, writesBoluses: writesBoluses)
            .Carbs.Should().ContainSingle().Which.StoredKeys.Should().Equal(stored.Carbs[0].SyncIdentifier!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_bolus_that_one_answer_holds_twice_changes_its_rows_once(bool v3)
    {
        var (boluses, carbs, _) = Find(Read(v3, new Sent(3), new Sent(3)), Read(v3, new Sent(2)));

        boluses.Should().ContainSingle();
        carbs.Should().ContainSingle();
    }

    /// <summary>
    /// A clock change gives two raw times one corrected time. Both meals fit the one stored row, so neither is written
    /// onto it, and the publish stores both.
    /// </summary>
    [Fact]
    public async Task Two_meals_whose_raw_times_have_one_corrected_time_are_both_stored()
    {
        var stored = Read(v3: false, new Sent(6));
        stored.Boluses.Clear();
        var read = Read(v3: false, new Sent(1.5), new Sent(4, Minute: 60));
        read.Carbs[1].Timestamp = Noon;
        var now = read with { Doses = [.. read.Doses.Select(dose => dose with { At = Noon })] };
        var store = new StoringConnectorPublisher();
        await store.PublishCarbIntakesAsync(stored.Carbs, "glooko-connector", WriteOrigin.Live);

        var changes = Find(now, stored, writesBoluses: false).Carbs;
        await store.ReplaceChangedCarbIntakesAsync(changes, "glooko-connector", WriteOrigin.Live);
        await store.PublishCarbIntakesAsync(now.Carbs, "glooko-connector", WriteOrigin.Live);

        store.Stored.Values.OfType<CarbIntake>().Select(row => row.SyncIdentifier)
            .Should().Contain(now.Carbs.Select(intake => intake.SyncIdentifier));
    }

    /// <summary>The bolus row holds the amount already, and the carbs row holds one from between.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Carbs_left_under_another_amount_than_their_bolus_take_the_id_of_the_bolus(bool v3)
    {
        var stored = Read(v3, new Sent(2)) with { Carbs = Read(v3, new Sent(1.5)).Carbs };

        var (boluses, carbs, _) = Find(Read(v3, new Sent(2)), stored);

        boluses.Should().BeEmpty();
        carbs.Should().ContainSingle().Which.StoredKeys.Should().Equal(stored.Carbs[0].SyncIdentifier!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Carbs_with_no_stored_bolus_stay_when_two_rows_or_two_records_fit(bool v3)
    {
        var two = Read(v3, new Sent(2), new Sent(3));
        two.Boluses.Clear();
        ShouldChangeNothing(Read(v3, new Sent(4)), two);

        var one = Read(v3, new Sent(2));
        one.Boluses.Clear();
        ShouldChangeNothing(Read(v3, new Sent(3), new Sent(4)), one);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Carbs_with_no_stored_bolus_stay_when_a_person_changed_a_row_of_that_time(bool v3)
    {
        var stored = Read(v3, new Sent(2), new Sent(3));
        stored.Boluses.Clear();
        stored.Carbs[0].Carbs = 50;

        ShouldChangeNothing(Read(v3, new Sent(4)), stored);
    }

    /// <summary>Carbs of a food have no sync key, and those of a carbs event or an extended bolus name their feed.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("glooko_carbs_event_1")]
    [InlineData("glooko_extended_carbs_1")]
    public void Carbs_that_came_with_no_bolus_are_not_taken_for_those_of_one(string? syncIdentifier)
    {
        var stored = Read(v3: false, new Sent(6));
        stored.Boluses.Clear();
        stored.Carbs[0].SyncIdentifier = syncIdentifier;
        stored.Carbs[0].LegacyId = syncIdentifier ?? "glooko_food_1";

        ShouldChangeNothing(Read(v3: false, new Sent(1.5)), stored);
    }

    [Fact]
    public void The_stored_rows_of_years_are_read_in_parts_that_cover_every_bolus_once()
    {
        var length = TimeSpan.FromDays(14);
        var doses = new[] { 0, 1, 9, 20, 900 }
            .SelectMany(day => Read(v3: false, new Sent(2, Minute: day * 24 * 60)).Doses)
            .ToList();

        var ranges = GlookoChangedDoses.StoredRanges(doses, length).ToList();

        ranges.Should().OnlyContain(range => range.To - range.From <= length + 2 * GlookoChangedDoses.Reach);
        ranges.Zip(ranges.Skip(1)).Should().OnlyContain(pair => pair.First.To < pair.Second.From);
        foreach (var at in doses.SelectMany(dose => new[]
            { dose.At - GlookoChangedDoses.Reach, dose.At, dose.At + GlookoChangedDoses.Reach }))
            ranges.Count(range => range.From <= at && at <= range.To).Should().Be(1);
    }

    /// <summary>The first bolus changed from 2 to 3 and its row kept its legacy id. A second one of 2 then arrives.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_later_bolus_with_the_first_amount_of_a_changed_one_is_stored_beside_it(bool v3)
    {
        var first = Read(v3, new Sent(2));
        var stored = Read(v3, new Sent(3));
        stored.Boluses[0].LegacyId = first.Boluses[0].LegacyId;
        var now = Read(v3, new Sent(3), new Sent(2));
        var kept = now.Boluses[0].LegacyId;

        GlookoChangedDoses.DropTakenLegacyIds(now.Boluses, stored.Boluses);

        now.Boluses[0].LegacyId.Should().Be(kept);
        now.Boluses[1].LegacyId.Should().BeNull();
        now.Boluses[1].SyncIdentifier.Should().Be(first.Boluses[0].SyncIdentifier);
        ShouldChangeNothing(now, stored);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_answer_with_a_bolus_that_cannot_be_read_is_not_complete(bool v3)
    {
        var doses = v3
            ? _mapper.Doses(new GlookoV3GraphResponse { Series = new GlookoV3Series { DeliveredBolus = [Point(new Sent(2)), null!], AutomaticBolus = [], InjectionBolus = [] } })
            : _mapper.Doses(new GlookoBatchData { NormalBoluses = [Record(new Sent(2)), null!] });

        doses.Should().ContainSingle().Which.Complete.Should().BeFalse();
        Read(v3, new Sent(2)).Doses.Should().ContainSingle().Which.Complete.Should().BeTrue();
    }

    [Fact]
    public void A_bolus_Glooko_marks_deleted_is_none_of_the_answers_boluses()
    {
        var deleted = Record(new Sent(2));
        deleted.SoftDeleted = true;

        _mapper.Doses(new GlookoBatchData { NormalBoluses = [deleted] }).Should().BeEmpty();
    }
}
