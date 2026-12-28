using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class UploadedRestTests
{
    private static Treatment Uploaded(string json) => JsonSerializer.Deserialize<Treatment>(json)!;

    /// <summary>What a record reads back from the database: every value a <see cref="JsonElement"/>.</summary>
    private static Dictionary<string, object?>? Persisted(Dictionary<string, object?>? record) =>
        record is null ? null : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(record));

    [Theory]
    [InlineData("id")]
    [InlineData("NSCLIENT_ID")]
    [InlineData("uuid")]
    [InlineData("app")]
    [InlineData("device")]
    [InlineData("basalOrigin")]
    [InlineData("originEvidence")]
    [InlineData("scheduledRate")]
    [InlineData("sysTime")]
    [InlineData("icfg")]
    [InlineData("$where")]
    [InlineData("a.b")]
    public void AFieldHeldElsewhere_OrNoDatabaseTakes_IsNotKept_NorTakenFromAnUpstreamCopy(string name)
    {
        UploadedRest.Keep(null, Uploaded($$"""{"{{name}}":"x"}"""), []).Should().BeNull();
        UploadedRest.LostBy(new Treatment(), Uploaded($$"""{"{{name}}":"x"}""")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("madeUp", 1, true, true)]
    [InlineData("madeUp", 2, false, true)]
    [InlineData("insulinInjections", 1, true, true)]
    [InlineData("insulinInjections", 2, true, false)]
    [InlineData("rawRate", 2, true, false)]
    [InlineData("isSMB", 2, true, true)]
    [InlineData("isSMB", 1, false, false)]
    public void AFieldOfTheDocumentAnEditReplaces_IsLostToIt_UnlessTheEditMakesItUntrue(string name, double insulin, bool automatic, bool lost)
    {
        var replaced = Uploaded($$"""{"insulin":1,"{{name}}":true}""");

        UploadedRest.LostBy(new Treatment { Insulin = insulin, Automatic = automatic }, replaced).Select(f => f.Key)
            .Should().Equal(lost ? [name] : []);
        UploadedRest.LostBy(new Treatment { Insulin = insulin, Automatic = automatic, KeepsUploadedRest = true }, replaced)
            .Should().BeEmpty("a record that keeps some keeps them all");
    }

    [Fact]
    public void ANullField_IsNotKept() =>
        UploadedRest.Keep(null, Uploaded("""{"madeUp":null}"""), []).Should().BeNull();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFieldThatRestatesTheDose_IsServedWithThatDoseOnly(bool persisted)
    {
        var bolus = new Bolus { Insulin = 0.1 + 0.2 };
        var record = UploadedRest.Keep(null, Uploaded("""{"insulinInjections":"[]","madeUp":1}"""), [], UploadedRest.DoseOf(bolus));
        if (persisted)
            record = Persisted(record);

        Treatment Serve(string? dose)
        {
            var treatment = new Treatment();
            UploadedRest.Restore(treatment, record, dose);
            return treatment;
        }

        Serve(UploadedRest.DoseOf(new Bolus { Insulin = 0.1 + 0.2 })).AdditionalProperties.Should().ContainKeys("insulinInjections", "madeUp");
        Serve(UploadedRest.DoseOf(new Bolus { Insulin = 0.4 })).AdditionalProperties!.Keys.Should().Equal("madeUp");
        Serve(UploadedRest.DoseOf(new Bolus { Insulin = 0.1 + 0.2, Duration = 30 })).AdditionalProperties!.Keys.Should().Equal("madeUp");
        Serve(null).AdditionalProperties!.Keys.Should().Equal("madeUp");
    }

    [Fact]
    public void AFieldTheRecordHoldsItself_IsNotKept_AndOneTheProjectionGave_StaysAsItIs()
    {
        var record = UploadedRest.Keep(null, Uploaded("""{"insulinType":"Fiasp","automatic":true,"madeUp":"kept"}"""), [UploadedRest.InsulinType]);
        var treatment = new Treatment { Automatic = false, AdditionalProperties = new() { ["madeUp"] = "projected" } };

        UploadedRest.Restore(treatment, record);

        treatment.InsulinType.Should().BeNull();
        treatment.Automatic.Should().BeFalse();
        treatment.AdditionalProperties["madeUp"].Should().Be("projected");
    }

    /// <summary>The bolus of a meal holds the insulin type, so one a person cleared does not come back from its carbs.</summary>
    [Fact]
    public void AMealTakesFromItsCarbs_OnlyFieldsNoModelReads()
    {
        var carbs = new CarbIntake { AdditionalProperties = UploadedRest.Keep(null, Uploaded("""{"insulinType":"Fiasp","isFPU":true}"""), []) };
        var meal = new Treatment();

        UploadedRest.RestoreCarbs(meal, carbs);

        meal.InsulinType.Should().BeNull();
        meal.AdditionalProperties!.Keys.Should().Equal("isFPU");
    }

    [Fact]
    public void AFieldAPatchNames_StaysAsItSentIt()
    {
        var edited = Uploaded("""{"insulin":2,"insulinInjections":"[2]","rawRate":1}""");

        UploadedRest.DropOutdated(edited, UploadedRest.StandingOf(Uploaded("""{"insulin":1}""")), ["insulin", "insulinInjections"]);

        edited.AdditionalProperties!.Keys.Should().Equal("insulinInjections");
    }

    /// <summary>The upstream document still has the field, and the edit replaces that document.</summary>
    [Fact]
    public void TheLastFieldAnEditTookAway_IsNotTakenBackFromUpstream()
    {
        var stored = new Treatment();
        UploadedRest.Restore(stored, UploadedRest.Keep(null, Uploaded("""{"madeUp":1}"""), []));
        stored.AdditionalProperties!.Remove("madeUp");

        var edited = new Treatment();
        UploadedRest.Restore(edited, Persisted(UploadedRest.Keep(null, stored, [])));

        UploadedRest.LostBy(edited, Uploaded("""{"madeUp":1}""")).Should().BeEmpty();
        UploadedRest.LostBy(new Treatment(), Uploaded("""{"madeUp":1}""")).Should().ContainSingle();
    }

    private static Treatment Combo(double? insulin = 2) =>
        new() { EventType = "Combo Bolus", Insulin = insulin, Duration = 45.4, EnteredInsulin = 5, SplitNow = 40, SplitExt = 60, Relative = 1.5 };

    private static object?[] ComboOf(Treatment t) => [t.DurationOnWire, t.EnteredInsulin, t.SplitNow, t.SplitExt, t.SetRelative];

    [Fact]
    public void AnEditOfARecordThatKeepsNone_TakesTheDurationAndSplitOfTheDocumentItReplaces()
    {
        var edit = new Treatment { EventType = "Combo Bolus", Insulin = 3, DurationIsNotKept = true, SplitNow = 50 };

        UploadedRest.TakeLost(edit, Combo());

        ComboOf(edit).Should().Equal(45.4, 5d, 50d, 60d, 1.5);
        edit.Insulin.Should().Be(3);
    }

    /// <summary>The document says nothing of a dose of another type, or of carbs whose bolus went.</summary>
    [Theory]
    [InlineData("Correction Bolus", 3d)]
    [InlineData("Combo Bolus", null)]
    public void ADocumentOfAnotherDose_GivesNothing(string eventType, double? insulin)
    {
        var edit = new Treatment { EventType = eventType, Insulin = insulin, DurationIsNotKept = true };

        UploadedRest.TakeLost(edit, Combo());

        ComboOf(edit).Should().Equal(0d, null, null, null, null);
    }

    [Theory]
    [InlineData(45.4, 45.4)]
    [InlineData(45, 45)]
    [InlineData(0, 0)]
    public void AKnownDuration_IsServedToTheFractionOnlyWhereTheDocumentHasTheSame(double known, double sent)
    {
        var edit = new Treatment { EventType = "Combo Bolus", Insulin = 2, Duration = known, KeepsUploadedRest = true };

        UploadedRest.TakeLost(edit, Combo());

        ComboOf(edit).Should().Equal(sent, null, null, null, null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFlagOfAnAnnouncement_IsKept_AndServedOnlyFromTheRecordThatHoldsIt(bool flag)
    {
        var uploaded = new Treatment { EventType = "Site Change", IsAnnouncement = flag };
        var holds = UploadedRest.Keep(null, uploaded, []);
        var other = UploadedRest.Keep(null, uploaded, []);
        UploadedRest.LeaveAnnouncementToAnother(other);

        Served(holds).IsAnnouncement.Should().Be(flag);
        Served(other).IsAnnouncement.Should().BeNull();

        static Treatment Served(Dictionary<string, object?>? record)
        {
            var treatment = new Treatment();
            UploadedRest.Restore(treatment, Persisted(record));
            treatment.AdditionalProperties.Should().BeNullOrEmpty("the model has the field");
            return treatment;
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, null)]
    public void AnEditTakesTheFlagOfTheDocumentItReplaces_UnlessItsRecordWouldHaveIt(bool keeps, bool? taken)
    {
        var edit = new Treatment { EventType = "Site Change", KeepsUploadedRest = keeps };

        UploadedRest.TakeLost(edit, new Treatment { EventType = "Site Change", IsAnnouncement = true });

        edit.IsAnnouncement.Should().Be(taken);
    }

    [Fact]
    public void AFlaggedTreatment_KeepsTheFingerprintItsRowsWereStoredWith()
    {
        var plain = new Treatment { EventType = "Site Change", Mills = 1_700_000_000_000 };
        var flagged = new Treatment { EventType = "Site Change", Mills = 1_700_000_000_000, IsAnnouncement = true };

        WriteBackFingerprint.Of(flagged).Should().Be(WriteBackFingerprint.Of(plain));
    }
}
