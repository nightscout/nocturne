using FluentValidation;
using Nocturne.Core.Clinical.Sleep;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.API.Validators.V4;

/// <summary>
/// Validates the <see cref="SleepSession"/> body of the V4 sleep session endpoints: each string at the length of the column
/// it is stored in, and a start and an end that is not before it, for the session and for each of its stages, and a time
/// for each of its biometric samples.
/// </summary>
/// <remarks>
/// A stage may lie outside its session. Only the V4 endpoints run this: connectors and imports write through
/// <see cref="Nocturne.Core.Contracts.Sleep.ISleepService"/>, which stores a session as its source gives it.
/// </remarks>
/// <seealso cref="Controllers.V4.SleepController"/>
public class SleepSessionValidator : AbstractValidator<SleepSession>
{
    public SleepSessionValidator()
    {
        RuleFor(x => x.Timezone).MaximumLength(ColumnLengths.SleepSession.Timezone);
        RuleFor(x => x.SourceDevice).MaximumLength(ColumnLengths.SleepSession.SourceDevice);
        RuleFor(x => x.SourceApp).MaximumLength(ColumnLengths.SleepSession.SourceApp);
        RuleFor(x => x.OriginalId).MaximumLength(ColumnLengths.SleepSession.OriginalId);
        RuleFor(x => x.DataSource).MaximumLength(RecordColumnLengths.Provenance);
        RuleFor(x => x.StartTime).TimestampRequired();
        RuleFor(x => x.EndTime).NotBefore(x => x.StartTime).TimestampRequired();
        RuleFor(x => x.SleepLatencyMs).Must(ms => ms is null || SleepReportCalculator.IsLatency(ms.Value))
            .WithMessage("{PropertyName} must be from 0 to a day");
        RuleForEach(x => x.Stages).NotNull().ChildRules(stage =>
        {
            stage.RuleFor(s => s.StartTime).TimestampRequired();
            stage.RuleFor(s => s.EndTime).NotBefore(s => s.StartTime).TimestampRequired();
        });
        RuleForEach(x => x.BiometricSamples).NotNull().ChildRules(sample =>
            sample.RuleFor(s => s.Timestamp).TimestampRequired());
    }
}
