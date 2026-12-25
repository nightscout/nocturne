using FluentValidation;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates a body whose lists have no small cap: a rule stops at the first item it refuses, so a body of
/// millions of null items makes one error for each list and not one for each item.
/// </summary>
public abstract class ManyItemBodyValidator<T> : AbstractValidator<T>
{
    protected ManyItemBodyValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
    }
}
