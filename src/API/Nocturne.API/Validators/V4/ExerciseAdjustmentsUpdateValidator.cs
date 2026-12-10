using FluentValidation;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="ExerciseAdjustmentsUpdate"/>: at most <see cref="MaxMarked"/> identities in each
/// list, each one that is; an opt-out is an override, and no identity is in both lists.
/// </summary>
public class ExerciseAdjustmentsUpdateValidator : AbstractValidator<ExerciseAdjustmentsUpdate>
{
    /// <summary>The most identities one save may mark, and the most it may opt out.</summary>
    public const int MaxMarked = 500;

    public ExerciseAdjustmentsUpdateValidator()
    {
        RuleFor(x => x.Marked).NotNull().Must(marked => marked is null || marked.Count <= MaxMarked)
            .WithMessage($"Mark at most {MaxMarked} temporary targets and overrides.");
        RuleForEach(x => x.Marked).NotNull().SetValidator(new AdjustmentIdentityValidator());
        RuleFor(x => x.NotExercise).NotNull().Must(notExercise => notExercise is null || notExercise.Count <= MaxMarked)
            .WithMessage($"Opt out at most {MaxMarked} overrides.");
        RuleForEach(x => x.NotExercise).NotNull().SetValidator(new AdjustmentIdentityValidator())
            .Must(identity => identity is null || identity.Kind == AdjustmentKind.Override)
            .WithMessage("Only an override can be opted out of exercise.");
        RuleFor(x => x).Must(NoIdentityInBothLists)
            .WithName(nameof(ExerciseAdjustmentsUpdate.NotExercise))
            .WithMessage("An override cannot be both marked as exercise and opted out of it.");
    }

    /// <summary>Compared as stored, so "Run" and a symbol-prefixed "Run" are one identity.</summary>
    private static bool NoIdentityInBothLists(ExerciseAdjustmentsUpdate update) =>
        !AdjustmentIdentity.NormalizedSet(update.Marked ?? [])
            .Intersect(AdjustmentIdentity.NormalizedSet(update.NotExercise ?? []))
            .Any();
}

/// <summary>Validates <see cref="AdjustmentIdentity"/>: a known kind and a name no longer than <see cref="AdjustmentIdentity.MaxNameLength"/>.</summary>
public class AdjustmentIdentityValidator : AbstractValidator<AdjustmentIdentity>
{
    public AdjustmentIdentityValidator()
    {
        RuleFor(x => x.Kind).IsInEnum();
        RuleFor(x => x.Name).MaximumLength(AdjustmentIdentity.MaxNameLength);
    }
}
