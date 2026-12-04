using FluentValidation;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="GoalRequest"/>: the dataset and field at the length of their columns, and the terms
/// (<see cref="GoalTermRules"/>). Whether the fact exists and may be a goal is checked against the reports engine
/// (<see cref="Reports.Goals.GoalCatalogue.Check"/>).
/// </summary>
public class GoalRequestValidator : AbstractValidator<GoalRequest>
{
    public GoalRequestValidator()
    {
        RuleFor(x => x.Dataset).NotEmpty().MaximumLength(ColumnLengths.Goal.Dataset);
        RuleFor(x => x.Field).NotEmpty().MaximumLength(ColumnLengths.Goal.Field);
        this.AddTermRules();
    }
}

/// <summary>Validates <see cref="GoalNextStepRequest"/>: its terms (<see cref="GoalTermRules"/>).</summary>
public class GoalNextStepRequestValidator : AbstractValidator<GoalNextStepRequest>
{
    public GoalNextStepRequestValidator() => this.AddTermRules();
}

/// <summary>The checks every goal request's terms take: days, a comparison and a finite value, each sent.</summary>
public static class GoalTermRules
{
    public static void AddTermRules<T>(this AbstractValidator<T> validator)
        where T : IGoalTerms
    {
        validator.RuleFor(x => x.Days).NotNull().WithMessage("Send the last N days the goal covers.");
        validator.RuleFor(x => x.Comparison).NotNull().WithMessage("Send a comparison: at least or at most.").IsInEnum();
        validator.RuleFor(x => x.Value).NotNull().WithMessage("Send a number.")
            .Must(value => value is null || double.IsFinite(value.Value)).WithMessage("Send a number.");
    }
}
