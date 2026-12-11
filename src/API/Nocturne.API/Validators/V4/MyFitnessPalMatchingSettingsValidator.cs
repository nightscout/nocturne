using FluentValidation;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="MyFitnessPalMatchingSettings"/>: the values the meal matcher can use. A window
/// of zero divides by zero when it scores a match, and a very large one overflows its date arithmetic.
/// </summary>
public class MyFitnessPalMatchingSettingsValidator : AbstractValidator<MyFitnessPalMatchingSettings>
{
    public MyFitnessPalMatchingSettingsValidator()
    {
        RuleFor(x => x.MatchTimeWindowMinutes)
            .InclusiveBetween(
                MyFitnessPalMatchingSettings.MinMatchTimeWindowMinutes,
                MyFitnessPalMatchingSettings.MaxMatchTimeWindowMinutes);
        RuleFor(x => x.MatchCarbTolerancePercent)
            .InclusiveBetween(
                MyFitnessPalMatchingSettings.MinCarbTolerance,
                MyFitnessPalMatchingSettings.MaxCarbTolerancePercent);
        RuleFor(x => x.MatchCarbToleranceGrams)
            .InclusiveBetween(
                MyFitnessPalMatchingSettings.MinCarbTolerance,
                MyFitnessPalMatchingSettings.MaxCarbToleranceGrams);
    }
}
