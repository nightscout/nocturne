using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Contracts.V4.Repositories;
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

    private sealed record Answer(GlookoDoses Doses, List<Bolus> Boluses, List<CarbIntake> Carbs);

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

    private static (List<ChangedRecord<Bolus>> Boluses, List<ChangedRecord<CarbIntake>> Carbs) Find(
        Answer now, Answer stored, (DateTime, DateTime)? window = null) =>
        GlookoChangedDoses.Find(now.Doses.Doses, window ?? Day, now.Boluses, now.Carbs, stored.Boluses, stored.Carbs);

    private static void ShouldChangeNothing(Answer now, Answer stored, (DateTime, DateTime)? window = null)
    {
        var (boluses, carbs) = Find(now, stored, window);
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

        var (boluses, carbs) = Find(now, stored);

        var bolus = boluses.Should().ContainSingle().Subject;
        bolus.StoredKeys.Should().Equal(stored.Boluses[0].LegacyId!);
        bolus.Record.Should().BeSameAs(now.Boluses[0]);
        var intake = carbs.Should().ContainSingle().Subject;
        intake.StoredKeys.Should().Equal(stored.Carbs[0].LegacyId!);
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

        Find(Read(v3, new Sent(3)), stored).Boluses.Should().BeEmpty();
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

        var (boluses, carbs) = Find(Read(v3: false, new Sent(3)), stored);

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

        var (boluses, carbs) = Find(Read(v3, new Sent(3)), stored);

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

        var (boluses, carbs) = Find(Read(v3, new Sent(1.5, Programmed: 6)), stored);

        boluses.Should().BeEmpty();
        carbs.Should().ContainSingle().Which.StoredKeys.Should().Equal(stored.Carbs[0].LegacyId!);
    }

    /// <summary>A dose of nothing is not published, so no record exists to write onto the stored bolus.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_dose_that_changed_to_nothing_keeps_its_stored_bolus_and_one_row_of_carbs(bool v3)
    {
        var (boluses, carbs) = Find(Read(v3, new Sent(0)), Read(v3, new Sent(2)));

        boluses.Should().BeEmpty();
        carbs.Should().ContainSingle();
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
    public void An_answer_with_a_bolus_that_cannot_be_read_says_so(bool v3)
    {
        var doses = v3
            ? _mapper.Doses(new GlookoV3GraphResponse { Series = new GlookoV3Series { DeliveredBolus = [Point(new Sent(2)), null!] } })
            : _mapper.Doses(new GlookoBatchData { NormalBoluses = [Record(new Sent(2)), null!] });

        doses.Unreadable.Should().BeTrue();
        doses.Doses.Should().ContainSingle();
        Read(v3, new Sent(2)).Doses.Unreadable.Should().BeFalse();
    }

    [Fact]
    public void A_bolus_Glooko_marks_deleted_is_none_of_the_answers_boluses()
    {
        var deleted = Record(new Sent(2));
        deleted.SoftDeleted = true;

        _mapper.Doses(new GlookoBatchData { NormalBoluses = [deleted] }).Doses.Should().BeEmpty();
    }
}
