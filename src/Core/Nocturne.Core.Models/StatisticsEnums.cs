using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// Interpretation of the Glycemia Risk Index (GRI) composite score, one per <see cref="GRIZone"/>.
/// The zones are those of the GRI grid of Klonoff et al. (2023), cited on <see cref="GlycemicRiskIndex"/>.
/// </summary>
/// <seealso cref="GlycemicRiskIndex"/>
/// <seealso cref="GRIZone"/>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GlycomicRiskInterpretation
{
    /// <summary>Excellent glycemic control - lowest risk</summary>
    [JsonPropertyName("excellent")]
    Excellent,

    /// <summary>Good glycemic control - low risk</summary>
    [JsonPropertyName("good")]
    Good,

    /// <summary>Moderate glycemic control - moderate risk</summary>
    [JsonPropertyName("moderate")]
    Moderate,

    /// <summary>Suboptimal glycemic control - high risk</summary>
    [JsonPropertyName("suboptimal")]
    Suboptimal,

    /// <summary>Poor glycemic control - very high risk</summary>
    [JsonPropertyName("poor")]
    Poor,

    [JsonPropertyName("unknown")]
    Unknown,
}

/// <summary>
/// Overall clinical target assessment level
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ClinicalAssessmentLevel
{
    /// <summary>Excellent - all or nearly all targets met</summary>
    [JsonPropertyName("excellent")]
    Excellent,

    /// <summary>Good - most targets met</summary>
    [JsonPropertyName("good")]
    Good,

    /// <summary>NeedsAttention - about half of targets met</summary>
    [JsonPropertyName("needsAttention")]
    NeedsAttention,

    /// <summary>NeedsSignificantImprovement - most targets not met</summary>
    [JsonPropertyName("needsSignificantImprovement")]
    NeedsSignificantImprovement,

    /// <summary>InsufficientData - at least one target could not be assessed, so no overall grade is given</summary>
    [JsonPropertyName("insufficientData")]
    InsufficientData,
}

/// <summary>
/// Glucose Management Indicator (GMI) interpretation level
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GlucoseManagementIndicatorLevel
{
    [JsonPropertyName("nonDiabetic")]
    NonDiabetic,

    [JsonPropertyName("prediabetes")]
    Prediabetes,

    [JsonPropertyName("wellControlled")]
    WellControlled,

    [JsonPropertyName("moderateControl")]
    ModerateControl,

    [JsonPropertyName("suboptimalControl")]
    SuboptimalControl,

    /// <summary>Poor control - intervention recommended</summary>
    [JsonPropertyName("poorControl")]
    PoorControl,
}

/// <summary>
/// Unified insight key for all clinical insight types (strengths, priority areas, actionable).
/// No <c>JsonPropertyName</c> attributes — values serialize as PascalCase to match NSwag-generated TypeScript enums.
/// Frontend code uses these keys to look up localized message strings.
/// </summary>
/// <seealso cref="LocalizedInsight"/>
/// <seealso cref="ClinicalTargetAssessment"/>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InsightKey
{
    // Strengths
    TimeInRangeExcellent,
    NoSevereHypoglycemia,
    VariabilityControlled,
    AllTargetsMet,

    // Priority areas
    ReduceSevereHypoglycemia,
    ReduceHypoglycemia,
    IncreaseTIR,
    ReduceSevereHyperglycemia,
    ReduceVariability,

    // Actionable insights
    TimeVeryLow,
    TimeBelowRange,
    TimeInRange,
    TimeVeryHigh,
    Variability,
    AllTargetsAchieved,
}
