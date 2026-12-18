using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V4;

[Trait("Category", "Unit")]
public class InsulinCatalogControllerTests
{
    [Fact]
    public void GetCatalog_ShouldReturnAllFormulations()
    {
        var controller = new InsulinCatalogController();
        var result = controller.GetCatalog();
        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var formulations = okResult.Value.Should().BeAssignableTo<IReadOnlyList<InsulinFormulation>>().Subject;
        formulations.Should().NotBeEmpty();
    }

    [Fact]
    public void GetCatalogByCategory_ShouldFilterCorrectly()
    {
        var controller = new InsulinCatalogController();
        var result = controller.GetCatalogByCategory(InsulinCategory.RapidActing);
        var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var formulations = okResult.Value.Should().BeAssignableTo<IReadOnlyList<InsulinFormulation>>().Subject;
        formulations.Should().OnlyContain(f => f.Category == InsulinCategory.RapidActing);
    }

    [Theory]
    [InlineData("Humalog", "humalog")]
    [InlineData("novolog kwikpen", "novorapid")]
    public void GetNameMatch_ShouldReturnTheFormulationTheNameHolds(string name, string id)
    {
        var result = new InsulinCatalogController().GetNameMatch(name);

        var match = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<InsulinNameMatch>().Subject;
        match.Formulation.Should().NotBeNull();
        match.Formulation!.Id.Should().Be(id);
    }

    [Theory]
    [InlineData("My diluted insulin")]
    [InlineData("Humalog Mix 75/25")]
    [InlineData("")]
    [InlineData(null)]
    public void GetNameMatch_ShouldReturnNoFormulationForANameTheCatalogueDoesNotHold(string? name)
    {
        var result = new InsulinCatalogController().GetNameMatch(name);

        var match = result.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<InsulinNameMatch>().Subject;
        match.Formulation.Should().BeNull();
    }
}
