using System.Text.Json;
using FluentValidation.TestHelper;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

[Trait("Category", "Unit")]
public class PatientInsulinValidatorTests
{
    private readonly PatientInsulinValidator _validator = new();

    [Fact]
    public void An_own_insulin_with_a_formulation_is_refused() =>
        _validator.TestValidate(new PatientInsulin { Name = "Mine", IsOwnInsulin = true, FormulationId = "fiasp" })
            .ShouldHaveValidationErrorFor(x => x.FormulationId)
            .WithErrorMessage("An own insulin has no catalog formulation.");

    [Fact]
    public void An_own_insulin_with_no_formulation_passes() =>
        _validator.TestValidate(new PatientInsulin { Name = "Mine", IsOwnInsulin = true })
            .ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void A_catalog_insulin_with_a_formulation_passes() =>
        _validator.TestValidate(new PatientInsulin { Name = "Fiasp", FormulationId = "fiasp" })
            .ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void A_body_that_still_sends_the_retired_custom_formulation_passes()
    {
        var insulin = JsonSerializer.Deserialize<PatientInsulin>(
            """{"name":"Mine","formulationId":"custom"}""", JsonSerializerOptions.Web)!;

        _validator.TestValidate(insulin).ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void A_formulation_the_catalogue_does_not_hold_is_refused() =>
        _validator.TestValidate(new PatientInsulin { Name = "Fiasp", FormulationId = "fiaps" })
            .ShouldHaveValidationErrorFor(x => x.FormulationId)
            .WithErrorMessage("No catalog formulation has the id 'fiaps'.");

    [Fact]
    public void An_insulin_with_no_formulation_passes() =>
        _validator.TestValidate(new PatientInsulin { Name = "Fiasp" })
            .ShouldNotHaveAnyValidationErrors();
}
