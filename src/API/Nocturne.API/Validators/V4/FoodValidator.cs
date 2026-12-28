using FluentValidation;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates the <see cref="Food"/> body of the V4 food endpoints: each string at the length of the column it is stored in.
/// </summary>
public class FoodValidator : AbstractValidator<Food>
{
    public FoodValidator()
    {
        RuleFor(x => x.Type).MaximumLength(ColumnLengths.Food.Type);
        RuleFor(x => x.Category).MaximumLength(ColumnLengths.Food.Category);
        RuleFor(x => x.Subcategory).MaximumLength(ColumnLengths.Food.Subcategory);
        RuleFor(x => x.Name).MaximumLength(ColumnLengths.Food.Name);
        RuleFor(x => x.Unit).MaximumLength(ColumnLengths.Food.Unit);
        RuleFor(x => x.DataSource).MaximumLength(ColumnLengths.Food.ExternalSource);
        RuleFor(x => x.Carbs).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.Fat).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.Protein).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.Portion).WithinLimit(ValueLimits.Unscaled);
        RuleFor(x => x.Energy).WithinLimit(ValueLimits.Unscaled);
        // A null item passes: the V4 actions refuse it themselves, and the v1 food update stores it as sent.
        RuleForEach(x => x.Foods)
            .Must(food => food is null
                || (ValueLimits.IsWithin(food.Carbs, ValueLimits.Grams)
                    && ValueLimits.IsWithin(food.Portion, ValueLimits.Unscaled)
                    && ValueLimits.IsWithin(food.Portions, ValueLimits.Unscaled)))
            .WithMessage($"The carbs of a food in a quick pick must be a number of at most {ValueLimits.Grams}, and its portions of at most {ValueLimits.Unscaled}");
    }
}
