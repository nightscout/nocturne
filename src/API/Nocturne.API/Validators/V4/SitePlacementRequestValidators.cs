using FluentValidation;
using Nocturne.API.Controllers.V4.Devices;
using Nocturne.Core.Constants;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates <see cref="UpdateSitePlacementRequest"/>: a note at its column length.</summary>
public class UpdateSitePlacementRequestValidator : AbstractValidator<UpdateSitePlacementRequest>
{
    public UpdateSitePlacementRequestValidator()
    {
        RuleFor(x => x.Notes).MaximumLength(ColumnLengths.SitePlacement.Notes);
    }
}

/// <summary>Validates <see cref="CreateSitePlacementRequest"/> as an update of the same fields.</summary>
public class CreateSitePlacementRequestValidator : AbstractValidator<CreateSitePlacementRequest>
{
    public CreateSitePlacementRequestValidator()
    {
        Include(new UpdateSitePlacementRequestValidator());
    }
}

/// <summary>Validates <see cref="SiteRotationSettingsUpdate"/>: no null kind.</summary>
public class SiteRotationSettingsUpdateValidator : AbstractValidator<SiteRotationSettingsUpdate>
{
    public SiteRotationSettingsUpdateValidator()
    {
        RuleForEach(x => x.Kinds).NotNull();
    }
}
