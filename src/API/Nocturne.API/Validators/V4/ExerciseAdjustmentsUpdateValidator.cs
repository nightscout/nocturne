using FluentValidation;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="ExerciseAdjustmentsUpdate"/>: at most <see cref="MaxMarked"/> identities,
/// each one that is.
/// </summary>
public class ExerciseAdjustmentsUpdateValidator : AbstractValidator<ExerciseAdjustmentsUpdate>
{
    /// <summary>The most identities one save may mark.</summary>
    public const int MaxMarked = 500;

    public ExerciseAdjustmentsUpdateValidator()
    {
        RuleFor(x => x.Marked).NotNull().Must(marked => marked.Count <= MaxMarked)
            .WithMessage($"Mark at most {MaxMarked} temporary targets and overrides.");
        RuleForEach(x => x.Marked).NotNull().SetValidator(new AdjustmentIdentityValidator());
    }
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
