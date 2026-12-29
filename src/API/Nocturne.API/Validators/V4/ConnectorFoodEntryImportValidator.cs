using FluentValidation;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates a <see cref="ConnectorFoodEntryImport"/>: each string at the length of the column it is stored in,
/// and its food through <see cref="ConnectorFoodImportValidator"/>.
/// </summary>
/// <seealso cref="Controllers.V4.Treatments.ConnectorFoodEntriesController"/>
public class ConnectorFoodEntryImportValidator : AbstractValidator<ConnectorFoodEntryImport>
{
    public ConnectorFoodEntryImportValidator()
    {
        RuleFor(x => x.ConnectorSource).MaximumLength(ColumnLengths.ConnectorFoodEntry.ConnectorSource);
        RuleFor(x => x.ExternalEntryId).MaximumLength(ColumnLengths.ConnectorFoodEntry.ExternalEntryId);
        RuleFor(x => x.ExternalFoodId).MaximumLength(ColumnLengths.ConnectorFoodEntry.ExternalFoodId);
        RuleFor(x => x.MealName).MaximumLength(ColumnLengths.ConnectorFoodEntry.MealName);
        RuleFor(x => x.ServingDescription).MaximumLength(ColumnLengths.ConnectorFoodEntry.ServingDescription);
        RuleFor(x => x.Food).SetInheritanceValidator(v => v.Add(new ConnectorFoodImportValidator()));
        RuleForEach(x => x.Nutrients).NotNull().SetValidator(new FoodNutrientValidator());
        RuleFor(x => x.ConsumedAt).WithinCalendar();
        RuleFor(x => x.LoggedAt).WithinCalendar();
        RuleFor(x => x.Carbs).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.Protein).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.Fat).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.Fiber).WithinLimit(ValueLimits.Grams);
        RuleFor(x => x.Energy).WithinLimit(ValueLimits.Unscaled);
        RuleFor(x => x.Servings).WithinLimit(ValueLimits.Unscaled);
    }
}

/// <summary>Validates one <see cref="FoodNutrient"/> of a food entry's jsonb nutrient list.</summary>
public class FoodNutrientValidator : AbstractValidator<FoodNutrient>
{
    public FoodNutrientValidator()
    {
        RuleFor(x => x.Nutrient).NotEmpty().MaximumLength(ColumnLengths.ConnectorFoodEntry.NutrientName);
        RuleFor(x => x.Unit).NotEmpty().MaximumLength(ColumnLengths.ConnectorFoodEntry.NutrientUnit);
        RuleFor(x => x.Amount).GreaterThanOrEqualTo(0).WithinLimit(ValueLimits.Unscaled);
    }
}
