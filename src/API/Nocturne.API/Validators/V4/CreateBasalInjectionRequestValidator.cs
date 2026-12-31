using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates <see cref="CreateBasalInjectionRequest"/> for the V4 basal injection endpoint: a timestamp,
/// the header caps of <see cref="RecordColumnRules"/>, a DataSource when a SyncIdentifier is supplied,
/// and Notes at its column length.
/// </summary>
/// <seealso cref="Controllers.V4.Treatments.BasalInjectionController"/>
public class CreateBasalInjectionRequestValidator : AbstractValidator<CreateBasalInjectionRequest>
{
    public CreateBasalInjectionRequestValidator()
    {
        RuleFor(x => x.RecordId).ChosenRecordId(x => x.SyncIdentifier);
        RuleFor(x => x.Timestamp).TimestampRequired();
        RuleFor(x => x.UtcOffset).WithinLimit(ValueLimits.UtcOffsetMinutes);
        RuleFor(x => x.Device).WithinProvenance();
        RuleFor(x => x.App).WithinProvenance();
        RuleFor(x => x.DataSource).WithinProvenance();
        RuleFor(x => x.SyncIdentifier).WithinSyncIdentifier();
        RuleFor(x => x.DataSource).DataSourceRequiredWithSyncIdentifier(x => x.SyncIdentifier);
        RuleFor(x => x.Site!).ValidSite(_ => SitePlacementKind.Injection).When(x => x.Site is not null);
        RuleFor(x => x.Notes).MaximumLength(ColumnLengths.BasalInjection.Notes);
        RuleFor(x => x.Units).WithinLimit(ValueLimits.InsulinUnits);
    }
}
