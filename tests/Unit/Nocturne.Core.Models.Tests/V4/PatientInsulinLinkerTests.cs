using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

[Trait("Category", "Unit")]
public class PatientInsulinLinkerTests
{
    private static PatientInsulin Insulin(string name, InsulinRole role = InsulinRole.Bolus, bool current = true, DateTime? created = null) =>
        new() { Id = Guid.CreateVersion7(), Name = name, Role = role, IsCurrent = current, CreatedAt = created ?? DateTime.UtcNow, Dia = 5, Peak = 55 };

    private static TreatmentInsulinContext Context(string name, double dia = 4.5, int peak = 50) =>
        new() { InsulinName = name, Dia = dia, Peak = peak };

    [Fact]
    public void ANameMatchLinksWhateverTheCase()
    {
        var fiasp = Insulin("Fiasp");

        PatientInsulinLinker.Link(Context("FIASP"), [Insulin("Lantus", InsulinRole.Basal), fiasp], InsulinRole.Bolus)!
            .PatientInsulinId.Should().Be(fiasp.Id);
    }

    [Fact]
    public void AnOwnInsulinIsNeverLinkedByItsNameOrByTheFormulationItsNameHolds()
    {
        var own = Insulin("Fiasp");
        own.IsOwnInsulin = true;

        PatientInsulinLinker.Link(Context("Fiasp"), [own], InsulinRole.Bolus).Should().BeNull();
        PatientInsulinLinker.Find(Context("Fiasp (Faster Aspart)"), [own], InsulinRole.Bolus).Should().BeNull();
    }

    [Fact]
    public void AnOwnInsulinIsLinkedByItsId()
    {
        var own = Insulin("Fiasp (diluted U10)");
        own.IsOwnInsulin = true;

        PatientInsulinLinker.Link(Context("Fiasp (diluted U10)"), own).PatientInsulinId.Should().Be(own.Id);
    }

    [Fact]
    public void AnInsulinWithNoFormulationAndNoFlagStillLinksByName()
    {
        var plain = Insulin("Fiasp (diluted U10)");

        PatientInsulinLinker.Link(Context("Fiasp (diluted U10)"), [plain], InsulinRole.Bolus)!
            .PatientInsulinId.Should().Be(plain.Id);
    }

    [Fact]
    public void AFormulationMatchLinksWhenNoNameMatches()
    {
        var humalog = Insulin("Humalog");

        PatientInsulinLinker.Link(Context("Insulin Lispro (Humalog)"), [humalog], InsulinRole.Bolus)!
            .PatientInsulinId.Should().Be(humalog.Id);
    }

    [Fact]
    public void OfSeveralInsulinsOfOneFormulationTheCurrentOneWinsThenTheOldest()
    {
        var old = Insulin("Humalog", created: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var newer = Insulin("Humalog KwikPen", created: new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var stopped = Insulin("Humalog U100", current: false, created: new DateTime(2018, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        PatientInsulinLinker.Find(Context("Insulin Lispro (Humalog)"), [stopped, newer, old], InsulinRole.Bolus)
            .Should().BeSameAs(old);
    }

    [Fact]
    public void OfSeveralCurrentInsulinsOfOneFormulationThePrimaryOneWins()
    {
        var created = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var older = Insulin("Humalog", created: created.AddYears(-1));
        var primary = Insulin("Humalog KwikPen", created: created);
        primary.IsPrimary = true;

        PatientInsulinLinker.Find(Context("Insulin Lispro (Humalog)"), [older, primary], InsulinRole.Bolus)
            .Should().BeSameAs(primary);
    }

    [Fact]
    public void OfSeveralInsulinsEqualInEveryWayTheLowestIdWins()
    {
        var created = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var (low, high) = (Insulin("Humalog", created: created), Insulin("Humalog KwikPen", created: created));
        (low.Id, high.Id) = (new Guid(1, 0, 0, new byte[8]), new Guid(2, 0, 0, new byte[8]));

        PatientInsulinLinker.Find(Context("Insulin Lispro (Humalog)"), [high, low], InsulinRole.Bolus)
            .Should().BeSameAs(low);
    }

    [Fact]
    public void AnInsulinsFormulationIdOutranksTheFormulationItsNameHolds()
    {
        var custom = Insulin("Fiasp");
        custom.FormulationId = "humalog";

        PatientInsulinLinker.Find(Context("Insulin Lispro (Humalog)"), [custom], InsulinRole.Bolus).Should().BeSameAs(custom);
        PatientInsulinLinker.Find(Context("Fiasp (Faster Aspart)"), [custom], InsulinRole.Bolus).Should().BeNull();
    }

    [Fact]
    public void AnInsulinWithACustomNameAndAFormulationIdLinksByTheFormulation()
    {
        var pen = Insulin("My pen");
        pen.FormulationId = "humalog";

        PatientInsulinLinker.Find(Context("Insulin Lispro (Humalog)"), [pen], InsulinRole.Bolus).Should().BeSameAs(pen);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Unknown")]
    [InlineData("Something nobody has")]
    public void AContextThatNamesNoInsulinThePersonHasIsNotLinked(string name) =>
        PatientInsulinLinker.Link(Context(name), [Insulin("Fiasp")], InsulinRole.Bolus).Should().BeNull();

    [Theory]
    [InlineData("Unknown")]
    [InlineData(" ")]
    public void AnInsulinNamedLikeAPlaceholderIsNotLinkedToAContextThatNamesNone(string name) =>
        PatientInsulinLinker.Link(Context(name), [Insulin(name)], InsulinRole.Bolus).Should().BeNull();

    [Fact]
    public void ABasalInsulinIsNotAFoundForABolus() =>
        PatientInsulinLinker.Link(Context("Lantus"), [Insulin("Lantus", InsulinRole.Basal)], InsulinRole.Bolus).Should().BeNull();

    [Fact]
    public void AnInsulinForBothRolesLinksForEither() =>
        PatientInsulinLinker.Link(Context("Fiasp"), [Insulin("Fiasp", InsulinRole.Both)], InsulinRole.Bolus).Should().NotBeNull();

    [Fact]
    public void AContextWithItsOwnTimesKeepsThemAndTakesOnlyTheLink()
    {
        var fiasp = Insulin("Fiasp");

        var linked = PatientInsulinLinker.Link(Context("Fiasp", dia: 4.5, peak: 50), fiasp);

        (linked.PatientInsulinId, linked.Dia, linked.Peak, linked.Curve).Should().Be((fiasp.Id, 4.5, 50, null));
    }

    [Fact]
    public void AnInsulinWithNoConcentrationLeavesTheOneTheContextHeld()
    {
        var fiasp = Insulin("Fiasp");

        var linked = PatientInsulinLinker.Link(Context("Fiasp", dia: 0, peak: 0) with { Concentration = 200 }, fiasp);

        linked.Concentration.Should().Be(200);
    }

    [Fact]
    public void AnInsulinWithAConcentrationWinsOverTheContexts()
    {
        var fiasp = Insulin("Fiasp");
        fiasp.Concentration = 300;

        var linked = PatientInsulinLinker.Link(Context("Fiasp", dia: 0, peak: 0) with { Concentration = 200 }, fiasp);

        linked.Concentration.Should().Be(300);
    }

    [Fact]
    public void AContextWithNoTimesTakesThePersonsInsulin()
    {
        var fiasp = Insulin("Fiasp");
        fiasp.Curve = "ultra-rapid";

        var linked = PatientInsulinLinker.Link(Context("Fiasp", dia: 0, peak: 0), fiasp);

        (linked.PatientInsulinId, linked.Dia, linked.Peak, linked.Curve).Should().Be((fiasp.Id, 5.0, 55, "ultra-rapid"));
    }
}
