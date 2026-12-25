using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Tests.Services;

/// <summary>Which links of a stored group are doses of their own (<see cref="HiddenDoseSplit"/>).</summary>
[Trait("Category", "Unit")]
public class HiddenDoseSplitTests
{
    private const string Direct = DeduplicationInput.UnknownDataSource;
    private const string Import = DataSources.NightscoutApiImport;
    private const string Connector = DataSources.GlookoConnector;
    private const string Trio = "app:trio";
    private const string Loop = "app:loop";

    private readonly Dictionary<Guid, HiddenDoseSplit.Row> _rows = [];
    private readonly List<LinkedRecordEntity> _links = [];
    private readonly List<IReadOnlyList<LinkedRecordEntity>> _near = [];

    [Theory]
    [InlineData(999, 1)]
    [InlineData(1000, 2)]
    [InlineData(20_000, 2)]
    public void Two_records_of_one_app_are_two_doses_from_one_second_apart(long gap, int doses)
    {
        Add("a", 0, Direct, Trio);
        Add("b", gap, Direct, Trio);

        Doses().Should().HaveCount(doses);
    }

    [Theory]
    [InlineData(Import, 2)]
    [InlineData(DataSources.Trio, 2)]
    [InlineData(Connector, 1)]
    [InlineData("Glooko-Connector", 1)]
    [InlineData(DataSources.NightscoutConnector, 1)]
    public void Uploads_and_imports_are_split_and_connectors_are_not(string source, int doses)
    {
        Add("a", 0, source, Trio);
        Add("b", 20_000, source, Trio);

        Doses().Should().HaveCount(doses);
        Plan().Unnamed.Should().BeFalse();
    }

    [Theory]
    [InlineData(Trio, Loop, false)]
    [InlineData(Trio, "device:pen", false)]
    [InlineData(Trio, null, true)]
    [InlineData(null, null, true)]
    public void A_pair_that_does_not_name_one_app_stays_one_and_is_told_of_when_it_names_none(
        string? first, string? second, bool unnamed)
    {
        Add("a", 0, Direct, first);
        Add("b", 20_000, Direct, second);

        Doses().Should().Equal("a b");
        Plan().Unnamed.Should().Be(unnamed);
    }

    [Fact]
    public void Two_sources_of_one_app_are_not_two_doses()
    {
        Add("direct", 0, Direct, Trio);
        Add("import", 20_000, Import, Trio);

        Doses().Should().Equal("direct import");
    }

    [Fact]
    public void Two_doses_that_two_apps_sent_are_two()
    {
        Add("trio1", 0, Direct, Trio);
        Add("loop1", 2_000, Direct, Loop);
        Add("trio2", 20_000, Direct, Trio);
        Add("loop2", 22_000, Direct, Loop);

        Doses().Should().Equal("trio1 loop1", "trio2 loop2");
    }

    [Fact]
    public void The_app_with_the_most_doses_says_how_many_there_are_and_each_copy_stays_with_the_nearest()
    {
        Add("loop1", 0, Direct, Loop);
        Add("trio1", 1_000, Direct, Trio);
        Add("unnamed", 11_500, Direct, null);
        Add("trio2", 12_000, Direct, Trio);
        Add("connector", 25_500, Connector, null);
        Add("trio3", 25_000, Direct, Trio);
        Add("loop2", 26_000, Direct, Loop);

        Doses().Should().Equal("trio1 loop1", "trio2 unnamed", "trio3 connector loop2");
    }

    [Fact]
    public void The_group_keeps_the_dose_that_holds_its_primary()
    {
        Add("a", 0, Direct, Trio, isPrimary: false);
        Add("b", 20_000, Direct, Trio, isPrimary: true);

        Doses().Should().Equal("b", "a");
    }

    /// <summary>0.6 s apart twice over: the first and the last are more than a second apart, and each is a copy of the middle one.</summary>
    [Fact]
    public void A_run_of_copies_less_than_a_second_apart_is_one_dose()
    {
        Add("a", 0, Direct, Trio);
        Add("b", 600, Direct, Trio);
        Add("c", 1_200, Direct, Trio);

        Doses().Should().Equal("a b c");
    }

    [Theory]
    [InlineData("legacy", null, null)]
    [InlineData(null, "sync", null)]
    [InlineData(null, null, "pump-7")]
    public void One_record_stored_twice_is_one_dose(string? legacyId, string? syncId, string? pumpRecordId)
    {
        Add("a", 0, Direct, Trio, legacyId: legacyId, syncId: syncId, pumpRecordId: pumpRecordId);
        Add("b", 20_000, Direct, Trio, legacyId: legacyId, syncId: syncId, pumpRecordId: pumpRecordId);

        Doses().Should().Equal("a b");
    }

    /// <summary>The last record is a copy of the first by its id and of the second by its time, so all three are one.</summary>
    [Fact]
    public void A_record_that_is_a_copy_of_two_joins_them()
    {
        Add("a", 0, Direct, Trio, syncId: "s");
        Add("b", 20_000, Direct, Trio);
        Add("c", 20_500, Direct, Trio, syncId: "s");

        Doses().Should().ContainSingle();
    }

    [Fact]
    public void A_deleted_record_is_no_dose()
    {
        Add("a", 0, Direct, Trio);
        Add("deleted", 20_000, Direct, Trio, deleted: true);

        Doses().Should().Equal("a deleted");
    }

    [Fact]
    public void A_deleted_record_goes_with_its_new_copy_however_near_another_dose_is()
    {
        Add("a", 0, Direct, Trio);
        Add("deleted", 1_000, Direct, Trio, deleted: true, legacyId: "x");
        Add("b", 20_000, Direct, Trio, legacyId: "x");

        Doses().Should().Equal("a", "b deleted");
    }

    /// <summary>A person who saw one of two doses may have put both into it.</summary>
    [Theory]
    [InlineData(4.0, 2.0)]
    [InlineData(2.0, 4.0)]
    public void A_group_whose_records_no_longer_hold_one_amount_stays_whole_and_is_told_of(double first, double second)
    {
        Add("a", 0, Direct, Trio, insulin: first);
        Add("b", 20_000, Direct, Trio, insulin: second);

        Doses().Should().Equal("a b");
        Plan().Unsure.Should().BeTrue();
    }

    [Fact]
    public void A_connectors_copy_a_person_edited_keeps_the_group_whole()
    {
        Add("connector", 0, Connector, null, insulin: 4);
        Add("a", 0, Direct, Trio);
        Add("b", 20_000, Direct, Trio);

        Plan().Unsure.Should().BeTrue();
        Plan().Added.Should().BeEmpty();
    }

    [Fact]
    public void An_edited_group_with_one_dose_is_not_told_of()
    {
        Add("a", 0, Direct, Trio, insulin: 4);
        Add("b", 1_500, Connector, Trio);

        Plan().Unsure.Should().BeFalse();
    }

    /// <summary>The links keep the times they were made with; the app has moved the first record onto the second since.</summary>
    [Theory]
    [InlineData(19_001, 1)]
    [InlineData(19_000, 2)]
    public void Two_records_whose_times_now_meet_are_one_dose(long movedTo, int doses)
    {
        Add("a", 0, Direct, Trio, now: movedTo);
        Add("b", 20_000, Direct, Trio);

        Doses().Should().HaveCount(doses);
    }

    [Fact]
    public void A_split_group_that_still_holds_a_dose_no_app_is_named_for_is_told_of()
    {
        Add("a", 0, Direct, Trio);
        Add("b", 10_000, Direct, Trio);
        Add("unnamed", 25_000, Direct, null);

        Doses().Should().Equal("a", "b unnamed");
        Plan().Unnamed.Should().BeTrue();
    }

    /// <summary>
    /// The connector's clock is ahead or behind, so its copy in the group is nearer to the other dose. Its copy
    /// outside says which one it is.
    /// </summary>
    [Theory]
    [InlineData(15_000, 35_000, "a in", "b")]
    [InlineData(5_000, -15_000, "a", "b in")]
    public void A_drifted_copy_stays_with_its_dose_when_the_other_copy_is_near(long inside, long outside, string first, string second)
    {
        Add("a", 0, Direct, Trio);
        Add("in", inside, Connector, null);
        Add("b", 20_000, Direct, Trio);
        AddNear("out", outside, Connector, null);

        Doses().Should().Equal(first, second);
    }

    [Theory]
    [InlineData(300_000, 320_000)]
    [InlineData(15_000, 51_000)]
    public void A_copy_near_that_the_reconcile_would_not_join_keeps_the_group_whole(long inside, long outside)
    {
        Add("a", 0, Direct, Trio);
        Add("in", inside, Connector, null);
        Add("b", 20_000, Direct, Trio);
        AddNear("out", outside, Connector, null);

        Doses().Should().ContainSingle();
        Plan().Unsure.Should().BeTrue();
    }

    [Fact]
    public void A_copy_near_with_none_in_the_group_keeps_it_whole()
    {
        Add("a", 0, Direct, Trio);
        Add("b", 20_000, Direct, Trio);
        AddNear("out", 25_000, Connector, null);

        Plan().Unsure.Should().BeTrue();
    }

    /// <summary>The merge guards on deleted records too, so one of the connector's beside the dose keeps its other copy out.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_deleted_copy_keeps_the_group_whole_unless_it_is_a_copy_near_written_again(bool inGroup, bool writtenAgain)
    {
        Add("a", 0, Direct, Trio);
        Add("in", 15_000, Connector, null);
        Add("b", 20_000, Direct, Trio);
        AddNear("out", 35_000, Connector, null, legacyId: "x");
        if (inGroup)
            Add("deleted", 18_000, Connector, null, deleted: true, legacyId: writtenAgain ? "x" : "y");
        else
            AddNear("deleted", 30_000, Connector, null, deleted: true, legacyId: writtenAgain ? "x" : "y");

        Plan().Unsure.Should().Be(!writtenAgain);
    }

    [Fact]
    public void A_deleted_copy_goes_with_the_copy_it_was_written_again_as()
    {
        Add("a", 0, Direct, Trio);
        Add("in", 15_000, Connector, null, legacyId: "x");
        Add("deleted", 18_000, Connector, null, deleted: true, legacyId: "x");
        Add("b", 20_000, Direct, Trio);
        AddNear("out", 35_000, Connector, null);

        Doses().Should().Equal("a in deleted", "b");
    }

    /// <summary>Every amount is within the tolerance of the shown one, and the hidden dose's is not within that of every copy.</summary>
    [Theory]
    [InlineData(1.97, true)]
    [InlineData(2.07, false)]
    public void A_copy_near_whose_amount_the_merge_would_refuse_keeps_the_group_whole(double outside, bool unsure)
    {
        Add("a", 0, Direct, Trio, insulin: 2.00);
        Add("in", 1_000, Connector, null, insulin: 1.98);
        Add("b", 20_000, Direct, Trio, insulin: 2.04);
        AddNear("out", 21_000, Connector, null, insulin: outside);

        Plan().Unsure.Should().Be(unsure);
    }

    /// <summary>The copy near is 25 seconds from its dose, and 34 from the third source's record that leads it.</summary>
    [Fact]
    public void A_copy_near_too_far_from_another_copy_of_its_dose_keeps_the_group_whole()
    {
        Add("early1", -9_000, DataSources.MyLifeConnector, null);
        Add("a", 0, Direct, Trio);
        Add("early2", 11_000, DataSources.MyLifeConnector, null);
        Add("b", 20_000, Direct, Trio);
        Add("in", 25_000, Connector, null);
        AddNear("out", 45_000, Connector, null);

        Plan().Unsure.Should().BeTrue();
    }

    /// <summary>The reconcile never joins two records of one source, so another app's copy would show beside the dose.</summary>
    [Fact]
    public void A_copy_near_from_another_app_of_the_same_source_keeps_the_group_whole()
    {
        Add("a", 0, Direct, Trio);
        Add("loop", 1_500, Direct, Loop);
        Add("b", 20_000, Direct, Trio);
        AddNear("out", 21_500, Direct, Loop);

        Plan().Unsure.Should().BeTrue();
    }

    [Fact]
    public void Groups_near_that_are_doses_of_the_app_or_hold_another_amount_or_are_deleted_do_not_count()
    {
        Add("a", 0, Direct, Trio);
        Add("b", 20_000, Direct, Trio);
        AddNear("next", 300_000, Direct, Trio);
        AddNear("other", 25_000, Connector, null, insulin: 5);
        AddNear("deleted", 25_000, Connector, null, deleted: true);

        Doses().Should().Equal(["a", "b"], "nothing near shows the dose the group hides");
    }

    [Theory]
    [InlineData("AAPS", null, null, "app:aaps")]
    [InlineData(null, "openaps://AndroidAPS", null, "app:aaps")]
    [InlineData(null, "loop://iPhone", null, "app:loop")]
    [InlineData(null, "freeaps-x", null, "app:iaps")]
    [InlineData(" My Pen App ", "loop://iPhone", null, "app:my pen app")]
    [InlineData(null, "Mom", "trio", "app:trio")]
    [InlineData(null, "Mom", "manual", "app:manual")]
    [InlineData(null, "Mom", "nightscout-api-import", null)]
    [InlineData(null, "Mom", null, null)]
    [InlineData("", "", "", null)]
    [InlineData(null, "Loopy", null, null)]
    [InlineData(null, "Trioli", null, null)]
    [InlineData(null, "Trio 0.2", null, "app:trio")]
    public void An_uploaded_row_names_its_app_and_never_a_person(string? app, string? device, string? source, string? sender) =>
        HiddenDoseSplit.SenderOf(
            new BolusEntity { App = app, Device = device, DataSource = source, AdditionalPropertiesJson = """{"enteredBy":"Mom"}""" },
            legacyId: "x").Should().Be(sender);

    [Theory]
    [InlineData("""{"device":"Pen 6"}""", "x", "device:pen 6")]
    [InlineData("""{"device":7}""", "x", null)]
    [InlineData("[]", "x", null)]
    [InlineData(null, "x", null)]
    [InlineData(null, null, "device:mom")]
    public void A_row_that_names_no_app_names_the_device_it_kept_or_a_v4_client_sent(string? kept, string? legacyId, string? sender) =>
        HiddenDoseSplit.SenderOf(new BolusEntity { Device = "Mom", AdditionalPropertiesJson = kept }, legacyId)
            .Should().Be(sender);

    private void Add(
        string name, long at, string source, string? sender, bool? isPrimary = null, bool deleted = false,
        string? legacyId = null, string? syncId = null, string? pumpRecordId = null, double insulin = 2, long? now = null)
    {
        var link = Link(name, at, source, isPrimary ?? _links.Count == 0);
        _links.Add(link);
        _rows[link.RecordId] = new HiddenDoseSplit.Row(
            new DuplicateMatching.RecordInfo(new MatchCriteria { Insulin = insulin }, deleted, LegacyId: legacyId, SyncIdentifier: syncId),
            now ?? at, sender, pumpRecordId);
    }

    private void AddNear(string name, long at, string source, string? sender, bool deleted = false, double insulin = 2, string? legacyId = null)
    {
        var link = Link(name, at, source, isPrimary: true);
        _near.Add([link]);
        _rows[link.RecordId] = new HiddenDoseSplit.Row(
            new DuplicateMatching.RecordInfo(new MatchCriteria { Insulin = insulin }, deleted, LegacyId: legacyId), at, sender, null);
    }

    private static LinkedRecordEntity Link(string name, long at, string source, bool isPrimary) => new()
    {
        RecordId = Guid.CreateVersion7(),
        RecordType = name,
        SourceTimestamp = at,
        DataSource = source,
        IsPrimary = isPrimary,
    };

    private HiddenDoseSplit.Plan Plan() => HiddenDoseSplit.PlanOf(RecordType.Bolus, _links, _near, _rows);

    /// <summary>The names of each dose's records, the dose that keeps the group first.</summary>
    private IEnumerable<string> Doses()
    {
        var plan = Plan();
        return new[] { plan.Kept }.Concat(plan.Added).Select(dose => string.Join(' ', dose.Select(l => l.RecordType)));
    }
}
