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

    [Fact]
    public void A_group_a_person_edited_stays_whole_and_is_told_of()
    {
        Add("a", 0, Direct, Trio, edited: true);
        Add("b", 20_000, Direct, Trio);

        Doses().Should().Equal("a b");
        Plan().Edited.Should().BeTrue();
    }

    [Fact]
    public void An_edited_group_with_one_dose_is_not_told_of()
    {
        Add("a", 0, Direct, Trio, edited: true);
        Add("b", 1_500, Connector, Trio);

        Plan().Edited.Should().BeFalse();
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
        string? legacyId = null, string? syncId = null, string? pumpRecordId = null, bool edited = false)
    {
        var id = Guid.CreateVersion7();
        _links.Add(new LinkedRecordEntity
        {
            Id = id,
            RecordId = id,
            RecordType = name,
            SourceTimestamp = at,
            DataSource = source,
            IsPrimary = isPrimary ?? _links.Count == 0,
        });
        _rows[id] = new HiddenDoseSplit.Row(
            new DuplicateMatching.RecordInfo(new MatchCriteria(), deleted, LegacyId: legacyId, SyncIdentifier: syncId),
            sender, pumpRecordId, edited);
    }

    private HiddenDoseSplit.Plan Plan() => HiddenDoseSplit.PlanOf(_links, _rows);

    /// <summary>The names of each dose's records, the dose that keeps the group first.</summary>
    private IEnumerable<string> Doses()
    {
        var plan = Plan();
        return new[] { plan.Kept }.Concat(plan.Added).Select(dose => string.Join(' ', dose.Select(l => l.RecordType)));
    }
}
