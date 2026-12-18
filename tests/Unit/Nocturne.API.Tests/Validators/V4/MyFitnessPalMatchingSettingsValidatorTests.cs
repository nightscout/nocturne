using FluentValidation.TestHelper;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

[Trait("Category", "Unit")]
public class MyFitnessPalMatchingSettingsValidatorTests
{
    private readonly MyFitnessPalMatchingSettingsValidator _validator = new();

    [Fact]
    public void TheDefaultsPass()
    {
        _validator.TestValidate(new MyFitnessPalMatchingSettings()).ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1440)]
    public void AWindowInsideTheBoundsPasses(int minutes)
    {
        _validator.TestValidate(new MyFitnessPalMatchingSettings { MatchTimeWindowMinutes = minutes })
            .ShouldNotHaveValidationErrorFor(x => x.MatchTimeWindowMinutes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1441)]
    [InlineData(int.MaxValue)]
    public void AWindowOutsideTheBoundsFails(int minutes)
    {
        _validator.TestValidate(new MyFitnessPalMatchingSettings { MatchTimeWindowMinutes = minutes })
            .ShouldHaveValidationErrorFor(x => x.MatchTimeWindowMinutes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void APercentToleranceInsideTheBoundsPasses(int percent)
    {
        _validator.TestValidate(new MyFitnessPalMatchingSettings { MatchCarbTolerancePercent = percent })
            .ShouldNotHaveValidationErrorFor(x => x.MatchCarbTolerancePercent);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void APercentToleranceOutsideTheBoundsFails(int percent)
    {
        _validator.TestValidate(new MyFitnessPalMatchingSettings { MatchCarbTolerancePercent = percent })
            .ShouldHaveValidationErrorFor(x => x.MatchCarbTolerancePercent);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public void AGramsToleranceInsideTheBoundsPasses(int grams)
    {
        _validator.TestValidate(new MyFitnessPalMatchingSettings { MatchCarbToleranceGrams = grams })
            .ShouldNotHaveValidationErrorFor(x => x.MatchCarbToleranceGrams);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1001)]
    [InlineData(int.MaxValue)]
    public void AGramsToleranceOutsideTheBoundsFails(int grams)
    {
        _validator.TestValidate(new MyFitnessPalMatchingSettings { MatchCarbToleranceGrams = grams })
            .ShouldHaveValidationErrorFor(x => x.MatchCarbToleranceGrams);
    }
}
