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
}
