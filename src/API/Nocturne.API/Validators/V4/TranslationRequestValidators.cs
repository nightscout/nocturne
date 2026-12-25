using FluentValidation;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.Core.Models.Translations;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="TranslationContributionRequest"/>: no null entry. <see cref="TranslationsController"/>
/// checks the rest, with a cap on the entries that differs by route.
/// </summary>
public class TranslationContributionRequestValidator : ManyItemBodyValidator<TranslationContributionRequest>
{
    public TranslationContributionRequestValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
    }
}

/// <summary>Validates <see cref="UpsertTranslationDraftsRequest"/>: no null entry.</summary>
public class UpsertTranslationDraftsRequestValidator : ManyItemBodyValidator<UpsertTranslationDraftsRequest>
{
    public UpsertTranslationDraftsRequestValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
    }
}
