using FluentValidation;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.Core.Models;

namespace Nocturne.API.Validators.V4;

/// <summary>Validates <see cref="GlycemicVariabilityRequest"/>: no null reading.</summary>
public class GlycemicVariabilityRequestValidator : ManyItemBodyValidator<GlycemicVariabilityRequest>
{
    public GlycemicVariabilityRequestValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
    }
}

/// <summary>Validates <see cref="TimeInRangeRequest"/>: no null reading.</summary>
public class TimeInRangeRequestValidator : ManyItemBodyValidator<TimeInRangeRequest>
{
    public TimeInRangeRequestValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
    }
}

/// <summary>Validates <see cref="GlucoseDistributionRequest"/>: no null reading or bin.</summary>
public class GlucoseDistributionRequestValidator : ManyItemBodyValidator<GlucoseDistributionRequest>
{
    public GlucoseDistributionRequestValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
        RuleForEach(x => x.Bins).NotNull();
    }
}

/// <summary>Validates <see cref="TreatmentSummaryRequest"/>: no null bolus or carb intake.</summary>
public class TreatmentSummaryRequestValidator : ManyItemBodyValidator<TreatmentSummaryRequest>
{
    public TreatmentSummaryRequestValidator()
    {
        RuleForEach(x => x.Boluses).NotNull();
        RuleForEach(x => x.CarbIntakes).NotNull();
    }
}

/// <summary>Validates <see cref="GlucoseAnalyticsRequest"/>: no null reading, bolus or carb intake.</summary>
public class GlucoseAnalyticsRequestValidator : ManyItemBodyValidator<GlucoseAnalyticsRequest>
{
    public GlucoseAnalyticsRequestValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
        RuleForEach(x => x.Boluses).NotNull();
        RuleForEach(x => x.CarbIntakes).NotNull();
    }
}

/// <summary>Validates <see cref="ExtendedGlucoseAnalyticsRequest"/>: no null reading, bolus or carb intake.</summary>
public class ExtendedGlucoseAnalyticsRequestValidator : ManyItemBodyValidator<ExtendedGlucoseAnalyticsRequest>
{
    public ExtendedGlucoseAnalyticsRequestValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
        RuleForEach(x => x.Boluses).NotNull();
        RuleForEach(x => x.CarbIntakes).NotNull();
    }
}

/// <summary>Validates <see cref="DataSufficiencyRequest"/>: no null reading.</summary>
public class DataSufficiencyRequestValidator : ManyItemBodyValidator<DataSufficiencyRequest>
{
    public DataSufficiencyRequestValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
    }
}

/// <summary>Validates <see cref="SiteChangeImpactRequest"/>: no null reading or device event.</summary>
public class SiteChangeImpactRequestValidator : ManyItemBodyValidator<SiteChangeImpactRequest>
{
    public SiteChangeImpactRequestValidator()
    {
        RuleForEach(x => x.Entries).NotNull();
        RuleForEach(x => x.DeviceEvents).NotNull();
    }
}

/// <summary>Validates <see cref="ClinicalAssessmentRequest"/>: no null item in the lists its analytics hold.</summary>
public class ClinicalAssessmentRequestValidator : ManyItemBodyValidator<ClinicalAssessmentRequest>
{
    public ClinicalAssessmentRequestValidator()
    {
        RuleForEach(x => x.Analytics.DataQuality.GapAnalysis.Gaps).NotNull()
            .When(x => x.Analytics?.DataQuality?.GapAnalysis is not null);
        When(x => x.Analytics?.ClinicalAssessment is not null, () =>
        {
            RuleForEach(x => x.Analytics.ClinicalAssessment!.ActionableInsights).NotNull();
            RuleForEach(x => x.Analytics.ClinicalAssessment!.PriorityAreas).NotNull();
            RuleForEach(x => x.Analytics.ClinicalAssessment!.Strengths).NotNull();
        });
    }
}

/// <summary>
/// Validates one <see cref="DayData"/> of an overall averages body: no null treatment, and the
/// figures the averages read. The body is a root array,
/// so <see cref="Controllers.V4.Base.V4BulkValidation.ValidateEachAsync{TRequest}"/> runs it.
/// </summary>
public class DayDataValidator : ManyItemBodyValidator<DayData>
{
    public DayDataValidator()
    {
        RuleFor(x => x.TreatmentSummary)
            .Must(summary => summary is { Totals: { Insulin: not null, Food: not null } })
            .WithMessage("The day's treatment totals are required.");
        RuleFor(x => x.TimeInRanges)
            .Must(ranges => ranges is { Percentages: not null })
            .WithMessage("The day's times in range are required.");
        RuleForEach(x => x.Treatments).NotNull();
    }
}
