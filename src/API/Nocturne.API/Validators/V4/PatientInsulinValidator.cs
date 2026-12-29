using FluentValidation;
using Nocturne.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates the <see cref="PatientInsulin"/> body: each string at the length of the column it is stored in, and an end
/// that is not before the start.
/// </summary>
public class PatientInsulinValidator : AbstractValidator<PatientInsulin>
{
    public PatientInsulinValidator()
    {
        RuleFor(x => x.Name).MaximumLength(ColumnLengths.PatientInsulin.Name);
        RuleFor(x => x.Notes).MaximumLength(ColumnLengths.PatientInsulin.Notes);
        RuleFor(x => x.FormulationId).MaximumLength(ColumnLengths.PatientInsulin.FormulationId);
        RuleFor(x => x.FormulationId)
            .Null()
            .When(x => x.IsOwnInsulin)
            .WithMessage("An own insulin has no catalog formulation.");
        RuleFor(x => x.FormulationId)
            .Must(id => InsulinCatalog.GetById(id!) is not null)
            .When(x => x.FormulationId is not null)
            .WithMessage(x => $"No catalog formulation has the id '{x.FormulationId}'.");
        RuleFor(x => x.Curve).MaximumLength(ColumnLengths.PatientInsulin.Curve);
        RuleFor(x => x.EndDate).NotBefore(x => x.StartDate);
        RuleFor(x => x.StartDate).WithinCalendar();
        RuleFor(x => x.EndDate).WithinCalendar();
        RuleFor(x => x.Dia).WithinLimit(ValueLimits.InsulinActionHours);
        RuleFor(x => x.Peak).WithinLimit(ValueLimits.Minutes);
    }
}
