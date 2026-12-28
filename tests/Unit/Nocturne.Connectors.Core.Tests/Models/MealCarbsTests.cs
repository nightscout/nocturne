using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Models;

/// <summary>Ids: <c>e1</c>, <c>e2</c> are entries, <c>b</c> and <c>b2</c> boluses that name no carbs, <c>n</c> one that names them.</summary>
public class MealCarbsTests
{
    private static readonly MealBolus Plain = new("b", NamesCarbs: false, Deleted: false);
    private static readonly MealBolus Plain2 = Plain with { LegacyId = "b2" };
    private static readonly MealBolus Named = new("n", NamesCarbs: true, Deleted: false);

    private readonly Dictionary<string, HeldCarbs> _live = [];
    private readonly Dictionary<string, HeldCarbs> _deletedByPerson = [];
    private readonly HashSet<string> _deletedBefore = [];
    private readonly List<CarbIntake> _records = [];
    private readonly List<MealEntry> _entries = [];

    private void Entry(string id, double carbs, params MealBolus[] boluses)
    {
        _entries.Add(new MealEntry(id, carbs, Deleted: false, boluses));
        _records.Add(new CarbIntake { LegacyId = id, Carbs = carbs });
    }

    private void GoneEntry(string id, double carbs, params MealBolus[] boluses) =>
        _entries.Add(new MealEntry(id, carbs, Deleted: true, boluses));

    private void NamedCarbs(double carbs) => _records.Add(new CarbIntake { LegacyId = "n", Carbs = carbs });

    private void Expect(string write, string delete)
    {
        var settled = MealCarbs.Settle(_records, _entries, _live, _deletedByPerson, _deletedBefore);
        string.Join(' ', settled.Write.Select(record => record.LegacyId)).Should().Be(write);
        string.Join(' ', settled.Delete.Order()).Should().Be(delete);
    }

    [Fact]
    public void The_carbs_a_bolus_names_stand_for_its_entries()
    {
        Entry("e1", 20, Named);
        Entry("e2", 10, Named);
        NamedCarbs(30);
        Expect("n", "");
    }

    [Theory]
    [InlineData(10, "e1 e2", "")]
    [InlineData(11, "n", "e1")]
    public void A_stored_entry_stays_when_the_entries_have_the_sum_the_bolus_names(double second, string write, string delete)
    {
        Entry("e1", 20, Named);
        Entry("e2", second, Named);
        NamedCarbs(30);
        _live["e1"] = new HeldCarbs(20, false);
        Expect(write, delete);
    }

    /// <summary>
    /// <c>c1</c> and <c>c2</c> are copies of <c>e1</c>. What a person deleted is given to the store, which refuses it.
    /// </summary>
    [Theory]
    [InlineData("", "", "n", "")]
    [InlineData("e1", "", "e1 e2", "")]
    [InlineData("c1", "", "c1 e2", "")]
    [InlineData("e1 c1 c2", "", "e1 c1 c2 e2", "")]
    [InlineData("n e1 c1", "", "n", "c1 e1")]
    [InlineData("", "c1", "c1 e2", "")]
    [InlineData("e2", "c1", "c1 e2", "")]
    [InlineData("", "n", "n", "")]
    [InlineData("c1", "n", "e1 c1 c2 n", "")]
    public void The_copies_of_an_entry_are_in_its_meal_once(string live, string deleted, string write, string delete)
    {
        Entry("e1", 20, Named);
        foreach (var copy in new[] { "c1", "c2" })
        {
            _entries.Add(_entries[0] with { LegacyId = copy, CopyOf = "e1" });
            _records.Add(new CarbIntake { LegacyId = copy, Carbs = 20 });
        }

        Entry("e2", 10, Named);
        NamedCarbs(30);
        foreach (var id in live.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            _live[id] = new HeldCarbs(20, false);
        foreach (var id in deleted.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            _deletedByPerson[id] = new HeldCarbs(20, false);

        Expect(write, delete);
    }

    /// <summary><c>o</c> holds the carbs of the bolus under an id that the source no longer has.</summary>
    [Theory]
    [InlineData("o", "", "", "n", "o")]
    [InlineData("o", "", "e1", "n", "o")]
    [InlineData("o e1", "", "", "n", "e1 o")]
    [InlineData("o", "o", "", "", "")]
    [InlineData("o e1", "e1", "", "e1 n", "")]
    public void The_carbs_of_a_bolus_under_an_earlier_id_go_on_under_the_new_one(
        string live, string edited, string deleted, string write, string delete)
    {
        Entry("e1", 30, Named);
        _entries.Add(new MealEntry("o", 30, Deleted: false, [Named]) { CopyOf = "n" });
        NamedCarbs(30);
        foreach (var id in live.Split(' '))
            _live[id] = new HeldCarbs(30, id == edited);
        if (deleted.Length > 0)
            _deletedByPerson[deleted] = new HeldCarbs(30, false);

        Expect(write, delete);
    }

    /// <summary><c>m</c> names nearly the same carbs as <c>n</c>. Only as a copy of it is it deleted with it.</summary>
    [Theory]
    [InlineData(true, "e1", "")]
    [InlineData(false, "m", "e1")]
    public void A_copy_of_a_bolus_a_person_deleted_is_left_out(bool copied, string write, string delete)
    {
        var other = Named with { LegacyId = "m", CopyOf = copied ? "n" : null };
        Entry("e1", 30, Named, other);
        _records.Add(new CarbIntake { LegacyId = "m", Carbs = 30.4 });
        _live["e1"] = new HeldCarbs(30, false);
        _deletedByPerson["n"] = new HeldCarbs(30, false);
        Expect(write, delete);
    }

    /// <summary><c>m</c> is a copy of <c>n</c> and names 0.4 g more.</summary>
    [Fact]
    public void An_entry_a_person_deleted_covers_each_copy_of_the_bolus()
    {
        Entry("e1", 30, Named, Named with { LegacyId = "m", CopyOf = "n" });
        NamedCarbs(30);
        _records.Add(new CarbIntake { LegacyId = "m", Carbs = 30.4 });
        _deletedByPerson["e1"] = new HeldCarbs(30, false);
        Expect("e1", "");
    }

    /// <summary><c>m</c> is a copy of <c>n</c>, which a person changed while <c>e1</c> was stored beside it.</summary>
    [Theory]
    [InlineData(true, "e1 m")]
    [InlineData(false, "e1")]
    public void An_entry_stays_beside_a_bolus_a_person_changed_whatever_its_copies_name(bool stored, string write)
    {
        Entry("e1", 30, Named, Named with { LegacyId = "m", CopyOf = "n" });
        _records.Add(new CarbIntake { LegacyId = "m", Carbs = 30.4 });
        _live["e1"] = new HeldCarbs(30, false);
        _live["n"] = new HeldCarbs(20, true);
        if (stored)
            _live["m"] = new HeldCarbs(30.4, false);
        Expect(write, "");
    }

    [Fact]
    public void A_copy_a_person_changed_stands_for_the_others()
    {
        Entry("e1", 30, Named);
        _entries.Add(_entries[0] with { LegacyId = "c1", CopyOf = "e1" });
        _records.Add(new CarbIntake { LegacyId = "c1", Carbs = 30 });
        NamedCarbs(30);
        _live["c1"] = new HeldCarbs(7, true);
        Expect("c1", "");
    }

    [Fact]
    public void An_entry_a_person_changed_stays_whatever_the_bolus_names()
    {
        Entry("e1", 5, Named);
        NamedCarbs(30);
        _live["e1"] = new HeldCarbs(7, true);
        Expect("e1", "");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_entry_a_person_deleted_covers_the_bolus_also_when_the_source_deleted_it(bool gone)
    {
        if (gone)
            GoneEntry("e1", 30, Named);
        else
            Entry("e1", 30, Named);
        NamedCarbs(30);
        _deletedByPerson["e1"] = new HeldCarbs(30, false);
        Expect(gone ? "" : "e1", "");
    }

    [Fact]
    public void A_stored_entry_that_is_gone_does_not_cover_the_bolus()
    {
        GoneEntry("e1", 30, Named);
        NamedCarbs(30);
        _live["e1"] = new HeldCarbs(30, false);
        Expect("n", "");
    }

    [Theory]
    [InlineData(false, false, "e1")]
    [InlineData(true, false, "")]
    [InlineData(false, true, "")]
    public void Of_carbs_stored_twice_the_entry_goes_unless_a_person_changed_one(bool ownEdited, bool bolusEdited, string delete)
    {
        Entry("e1", 30, Named);
        NamedCarbs(40);
        _live["e1"] = new HeldCarbs(30, ownEdited);
        _live["n"] = new HeldCarbs(40, bolusEdited);
        Expect(delete.Length > 0 ? "n" : "e1 n", delete);
    }

    [Fact]
    public void Of_carbs_stored_twice_the_entry_goes_also_when_only_the_entry_is_read()
    {
        Entry("e1", 30, Named);
        _live["e1"] = new HeldCarbs(30, false);
        _live["n"] = new HeldCarbs(30, false);
        Expect("", "e1");
    }

    [Fact]
    public void Of_carbs_stored_twice_all_entries_stay_when_a_person_changed_one_of_them()
    {
        Entry("e1", 20, Named);
        Entry("e2", 10, Named);
        _live["e1"] = new HeldCarbs(25, true);
        _live["e2"] = new HeldCarbs(10, false);
        _live["n"] = new HeldCarbs(30, false);
        Expect("e1 e2", "");
    }

    [Fact]
    public void Carbs_a_person_changed_on_the_bolus_stand_for_an_entry_that_is_not_stored()
    {
        Entry("e1", 30, Named);
        _live["n"] = new HeldCarbs(45, true);
        Expect("", "");
    }

    [Fact]
    public void The_carbs_of_one_meal_do_not_stand_for_an_entry_of_another()
    {
        Entry("e1", 20, Named, Plain);
        Entry("e2", 30, Plain with { LegacyId = "b2" });
        NamedCarbs(20);
        _live["b"] = new HeldCarbs(30, false);
        Expect("e2 n", "");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Carbs_a_person_deleted_from_a_bolus_do_not_come_back_with_its_entries(bool bolusGone)
    {
        var named = Named with { Deleted = bolusGone };
        Entry("e1", 20, named);
        Entry("e2", 10, named);
        _deletedByPerson["n"] = new HeldCarbs(30, false);
        Expect("", "");
    }

    [Fact]
    public void A_stored_entry_stays_when_a_person_deleted_the_carbs_of_the_bolus()
    {
        Entry("e1", 5, Named);
        NamedCarbs(30);
        _live["e1"] = new HeldCarbs(5, false);
        _deletedByPerson["n"] = new HeldCarbs(30, false);
        // The store refuses what a person deleted, so writing "n" brings nothing back.
        Expect("e1 n", "");
    }

    [Fact]
    public void Carbs_of_a_bolus_that_is_gone_do_not_stand_for_its_entry()
    {
        Entry("e1", 30, Named with { Deleted = true }, Plain with { Deleted = true });
        _live["n"] = new HeldCarbs(30, false);
        _live["b"] = new HeldCarbs(30, false);
        Expect("e1", "");
    }

    [Theory]
    [InlineData(30.0, false, "e2")]
    [InlineData(25.0, false, "e1 e2")]
    [InlineData(45.0, true, "e2")]
    public void Carbs_under_a_bolus_that_names_none_stand_for_one_entry_of_their_amount(double held, bool edited, string write)
    {
        Entry("e1", 30, Plain);
        Entry("e2", 30, Plain);
        _live["b"] = new HeldCarbs(held, edited);
        Expect(write, "");
    }

    [Theory]
    [InlineData(30.0, "e2")]
    [InlineData(null, "e2")]
    [InlineData(25.0, "e1 e2")]
    public void Carbs_a_person_deleted_there_stand_for_one_entry_too(double? held, string write)
    {
        Entry("e1", 30, Plain);
        Entry("e2", 30, Plain);
        _deletedByPerson["b"] = new HeldCarbs(held, false);
        Expect(write, "");
    }

    [Fact]
    public void Carbs_a_person_changed_there_stand_for_the_entry_most_likely_beside_that_bolus()
    {
        Entry("e1", 30, Plain with { LegacyId = "b2" }, Plain);
        Entry("e2", 20, Plain, Plain with { LegacyId = "b3" });
        _live["b"] = new HeldCarbs(45, true);
        Expect("e1", "");
    }

    [Theory]
    [InlineData(false, "", "")]
    [InlineData(true, "e1", "b")]
    public void An_entry_accounts_for_the_carbs_of_one_bolus_only(bool stored, string write, string delete)
    {
        Entry("e1", 30, Plain, Plain with { LegacyId = "b2" });
        _live["b"] = _live["b2"] = new HeldCarbs(30, false);
        if (stored)
            _live["e1"] = new HeldCarbs(30, false);
        Expect(write, delete);
    }

    [Fact]
    public void A_copy_a_person_deleted_from_one_bolus_does_not_keep_the_copy_under_another()
    {
        Entry("e1", 30, Plain, Plain with { LegacyId = "b2" });
        _live["e1"] = _live["b2"] = new HeldCarbs(30, false);
        _deletedByPerson["b"] = new HeldCarbs(30, false);
        Expect("e1", "b2");
    }

    [Fact]
    public void Carbs_there_stand_for_an_entry_that_is_not_stored_before_one_that_is()
    {
        Entry("e1", 30, Plain);
        Entry("e2", 30, Plain);
        _live["e1"] = new HeldCarbs(30, false);
        _live["b"] = new HeldCarbs(30, false);
        Expect("e1", "");
    }

    [Theory]
    [InlineData(false, "b")]
    [InlineData(true, "")]
    public void An_entry_stored_beside_the_same_carbs_there_stays_alone_unless_a_person_changed_it(bool edited, string delete)
    {
        Entry("e1", 30, Plain);
        _live["e1"] = new HeldCarbs(30, edited);
        _live["b"] = new HeldCarbs(30, false);
        Expect("e1", delete);
    }

    [Theory]
    [InlineData(30, false, "b")]
    [InlineData(25, false, "")]
    [InlineData(45, true, "")]
    public void The_carbs_there_go_with_an_entry_of_their_amount(double held, bool edited, string delete)
    {
        GoneEntry("e1", 30, Plain);
        _live["b"] = new HeldCarbs(held, edited);
        Expect("", delete);
    }

    [Theory]
    [InlineData(30, "", "")]
    [InlineData(40, "n", "b")]
    public void Carbs_there_count_as_the_stored_entry_of_the_bolus_that_names_them(double named, string write, string delete)
    {
        Entry("e1", 30, Named, Plain);
        NamedCarbs(named);
        _live["b"] = new HeldCarbs(30, false);
        Expect(write, delete);
    }

    [Theory]
    [InlineData(30, false, "")]
    [InlineData(40, true, "n")]
    public void Carbs_a_person_deleted_there_cover_the_bolus_that_names_them_and_no_other_amount(
        double named, bool edited, string write)
    {
        Entry("e1", 30, Named, Plain);
        NamedCarbs(named);
        _deletedByPerson["b"] = new HeldCarbs(30, edited);
        Expect(write, "");
    }

    [Fact]
    public void An_entry_that_is_gone_takes_the_carbs_of_one_bolus_along()
    {
        GoneEntry("e1", 30, Plain, Plain2);
        _live["e1"] = _live["b"] = _live["b2"] = new HeldCarbs(30, false);
        Expect("", "b");
    }

    [Fact]
    public void An_entry_a_person_deleted_does_not_hide_a_bolus_of_another_amount()
    {
        Entry("e1", 5, Named);
        NamedCarbs(80);
        _deletedByPerson["e1"] = new HeldCarbs(5, false);
        Expect("n", "");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Carbs_added_to_a_bolus_after_its_entry_went_stay_also_when_the_entry_came_back_and_goes_again(bool cameBack)
    {
        GoneEntry("e1", 30, Plain);
        _deletedBefore.Add("e1");
        if (cameBack)
            _live["e1"] = new HeldCarbs(30, false);
        _live["b"] = new HeldCarbs(30, false);
        Expect("", "");
    }

    [Theory]
    [InlineData(false, "n", "e1")]
    [InlineData(true, "e1", "")]
    public void An_entry_that_is_not_written_counts_towards_the_sum_only_when_it_is_stored(bool stored, string write, string delete)
    {
        Entry("e1", 20, Named);
        _entries.Add(new MealEntry("e2", 10, Deleted: false, [Named]));
        NamedCarbs(30);
        _live["e1"] = new HeldCarbs(20, false);
        if (stored)
            _live["e2"] = new HeldCarbs(10, false);
        Expect(write, delete);
    }

    [Fact]
    public void An_entry_a_person_deleted_covers_the_bolus_when_another_entry_comes_later()
    {
        Entry("e1", 30, Named);
        Entry("e2", 10, Named);
        NamedCarbs(30);
        _deletedByPerson["e1"] = new HeldCarbs(30, false);
        Expect("e1 e2", "");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_of_two_entries_that_a_person_deleted_covers_the_bolus_that_names_their_sum(bool gone)
    {
        if (gone)
            GoneEntry("e1", 20, Named);
        else
            Entry("e1", 20, Named);
        Entry("e2", 10, Named);
        NamedCarbs(30);
        _deletedByPerson["e1"] = new HeldCarbs(20, false);
        Expect(gone ? "e2" : "e1 e2", "");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Carbs_under_two_boluses_stand_for_two_entries_when_one_entry_is_beside_both(bool deletedByPerson)
    {
        Entry("e1", 30, Plain, Plain2);
        Entry("e2", 30, Plain);
        _live["b"] = new HeldCarbs(30, false);
        (deletedByPerson ? _deletedByPerson : _live)["b2"] = new HeldCarbs(30, false);
        Expect("", "");
    }

    [Fact]
    public void Carbs_under_three_boluses_stand_for_a_chain_of_three_entries()
    {
        MealBolus plain3 = Plain with { LegacyId = "b3" };
        Entry("e1", 30, Plain, Plain2);
        Entry("e2", 30, Plain2, plain3);
        Entry("e3", 30, Plain);
        _live["b"] = _live["b2"] = _live["b3"] = new HeldCarbs(30, false);
        Expect("", "");
    }

    [Fact]
    public void Carbs_under_a_bolus_go_to_the_entry_nearest_to_it_when_each_entry_can_have_some()
    {
        Entry("e1", 30, Plain2, Plain);
        Entry("e2", 30, Plain, Plain2);
        _live["b"] = new HeldCarbs(30, false);
        Expect("e1", "");
    }

    [Fact]
    public void An_entry_keeps_the_carbs_it_got_when_no_other_can_have_the_rest()
    {
        Entry("e1", 30, Plain, Plain2);
        _live["b"] = new HeldCarbs(45, true);
        _live["b2"] = new HeldCarbs(30, false);
        Expect("", "");
    }

    [Fact]
    public void Carbs_that_fit_an_entry_only_by_their_place_do_not_take_it_across_an_amount_that_differs()
    {
        Entry("e1", 30, Plain, Plain2);
        Entry("e2", 20, Plain);
        _live["b"] = _live["b2"] = new HeldCarbs(30, false);
        Expect("e2", "");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Of_two_records_beside_a_stored_entry_one_goes_with_the_entry_that_is_gone(bool goneFirst)
    {
        if (goneFirst)
            GoneEntry("e2", 30, Plain);
        Entry("e1", 30, Plain, Plain2);
        if (!goneFirst)
            GoneEntry("e2", 30, Plain);
        _live["e1"] = _live["b"] = _live["b2"] = new HeldCarbs(30, false);
        Expect("e1", "b b2");
    }

    [Fact]
    public void A_record_covers_an_unstored_entry_before_it_goes_as_the_copy_of_a_stored_one()
    {
        Entry("e1", 30, Plain, Plain2);
        Entry("e2", 30, Plain);
        _live["e1"] = _live["b"] = _live["b2"] = new HeldCarbs(30, false);
        Expect("e1", "b2");
    }

    [Fact]
    public void The_record_an_entry_is_left_with_counts_towards_the_bolus_that_names_its_carbs()
    {
        Entry("e1", 30, Named, Plain, Plain2);
        Entry("e2", 30, Plain with { LegacyId = "b3" }, Plain);
        NamedCarbs(40);
        _live["b"] = _live["b2"] = new HeldCarbs(30, false);
        Expect("n", "b2");
    }

    [Fact]
    public void A_record_moves_on_to_let_another_cover_an_entry_before_that_one_goes_as_a_copy()
    {
        Entry("e1", 30, Plain, Plain2);
        Entry("e2", 30, Plain);
        Entry("e3", 30, Plain2);
        _live["e3"] = _live["b"] = _live["b2"] = new HeldCarbs(30, false);
        Expect("e3", "");
    }
}
