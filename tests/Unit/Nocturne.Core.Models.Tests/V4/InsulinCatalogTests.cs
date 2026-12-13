using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.V4;

public class InsulinCatalogTests
{
    [Fact]
    public void GetAll_ShouldReturnNonEmptyList()
    {
        var catalog = InsulinCatalog.GetAll();
        catalog.Should().NotBeEmpty();
    }

    [Fact]
    public void GetAll_ShouldContainHumalog()
    {
        var catalog = InsulinCatalog.GetAll();
        catalog.Should().Contain(f => f.Id == "humalog" && f.Name == "Humalog (Insulin Lispro)");
    }

    [Fact]
    public void GetAll_ShouldHaveUniqueIds()
    {
        var catalog = InsulinCatalog.GetAll();
        catalog.Select(f => f.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void GetAll_AllEntriesShouldHaveValidDefaults()
    {
        var catalog = InsulinCatalog.GetAll();
        foreach (var formulation in catalog)
        {
            formulation.DefaultDia.Should().BeGreaterThan(0, $"{formulation.Name} DIA");
            formulation.DefaultPeak.Should().BeGreaterThan(0, $"{formulation.Name} Peak");
            formulation.Curve.Should().BeOneOf("rapid-acting", "ultra-rapid", "bilinear", $"{formulation.Name} Curve");
            formulation.Concentration.Should().BeGreaterThan(0, $"{formulation.Name} Concentration");
        }
    }

    [Fact]
    public void GetById_ShouldReturnMatchingFormulation()
    {
        var result = InsulinCatalog.GetById("fiasp");
        result.Should().NotBeNull();
        result!.Name.Should().Be("Fiasp (Faster Aspart)");
        result.Curve.Should().Be("ultra-rapid");
    }

    [Fact]
    public void GetById_UnknownId_ShouldReturnNull()
    {
        var result = InsulinCatalog.GetById("nonexistent");
        result.Should().BeNull();
    }

    [Fact]
    public void GetByCategory_ShouldFilterCorrectly()
    {
        var rapid = InsulinCatalog.GetByCategory(InsulinCategory.RapidActing);
        rapid.Should().NotBeEmpty();
        rapid.Should().OnlyContain(f => f.Category == InsulinCategory.RapidActing);
    }

    [Fact]
    public void Custom_ShouldExistWithDefaultValues()
    {
        var custom = InsulinCatalog.GetById("custom");
        custom.Should().NotBeNull();
        custom!.Category.Should().Be(InsulinCategory.RapidActing);
        custom.Concentration.Should().Be(100);
    }

    [Theory]
    [InlineData("humalog-u10", 10)]
    [InlineData("humalog-u40", 40)]
    [InlineData("humalog-u50", 50)]
    [InlineData("novorapid-u10", 10)]
    [InlineData("novorapid-u40", 40)]
    [InlineData("novorapid-u50", 50)]
    [InlineData("fiasp-u10", 10)]
    public void GetById_DilutedFormulations_ReturnsExpectedConcentration(string id, int expectedConcentration)
    {
        var formulation = InsulinCatalog.GetById(id);

        formulation.Should().NotBeNull();
        formulation!.Concentration.Should().Be(expectedConcentration);
    }

    [Fact]
    public void GetByCategory_RapidActing_IncludesDilutedVariants()
    {
        var rapidActing = InsulinCatalog.GetByCategory(InsulinCategory.RapidActing);

        rapidActing.Should().Contain(f => f.Concentration == 10);
        rapidActing.Should().Contain(f => f.Concentration == 40);
        rapidActing.Should().Contain(f => f.Concentration == 50);
    }

    [Theory]
    [InlineData("Tresiba®U100", "tresiba")]
    [InlineData("Humalog", "humalog")]
    [InlineData("HumalogU200", "humalog-u200")]
    [InlineData("Humalog U-200 KwikPen", "humalog-u200")]
    [InlineData("HUMALOGU200KwikPen", "humalog-u200")]
    [InlineData("Humulin R U-500", "humulin-r-u500")]
    [InlineData("NovoLog®", "novorapid")]
    [InlineData("novolog", "novorapid")]
    [InlineData("NovoRapid", "novorapid")]
    [InlineData("Liprolog", "humalog")]
    [InlineData("Basaglar KwikPen", "lantus")]
    [InlineData("Abasaglar®", "lantus")]
    [InlineData("Semglee", "lantus")]
    [InlineData("Rezvoglar", "lantus")]
    public void MatchName_NamesAnIdOrAnAliasAsWholeWords_ReturnsItsFormulation(string name, string expectedId)
    {
        InsulinCatalog.MatchName(name)!.Id.Should().Be(expectedId);
    }

    [Theory]
    [InlineData("NovoLog Mix 70/30")]
    [InlineData("Humalog®MIX75/25")]
    [InlineData("Novolog 70/30")]
    [InlineData("Humalog 75/25")]
    [InlineData("Novolog 70 / 30")]
    [InlineData("Basaglar Mix")]
    [InlineData("Insulin Lispro")]
    [InlineData("Humulin® N")]
    [InlineData("NovoLogue")]
    [InlineData("Lantusa")]
    [InlineData("Basaglarx")]
    [InlineData("Custom")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void MatchName_NamesNoFormulation_ReturnsNull(string? name)
    {
        InsulinCatalog.MatchName(name).Should().BeNull();
    }

    [Fact]
    public void MatchName_AnIdOutranksAnAlias()
    {
        InsulinCatalog.MatchName("Liprolog Fiasp")!.Id.Should().Be("fiasp");
        InsulinCatalog.MatchName("Fiasp Liprolog")!.Id.Should().Be("fiasp");
    }

    [Fact]
    public void MatchName_EveryAliasOfTheCatalogueMatchesItsFormulation()
    {
        foreach (var formulation in InsulinCatalog.GetAll().Where(f => f.Aliases.Count > 0))
        {
            foreach (var alias in formulation.Aliases)
                InsulinCatalog.MatchName($"{alias}®")!.Id.Should().Be(formulation.Id, alias);
        }
    }

    [Fact]
    public void GetNamed_HoldsNoCustomEntry_AndGetAllStillDoes()
    {
        InsulinCatalog.GetNamed().Should().NotContain(f => f.Id == InsulinCatalog.CustomId);
        InsulinCatalog.GetByCategory(InsulinCategory.RapidActing).Should().NotContain(f => f.Id == InsulinCatalog.CustomId);
        InsulinCatalog.GetAll().Should().Contain(f => f.Id == InsulinCatalog.CustomId);
    }
}
