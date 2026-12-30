using System.Globalization;
using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// Comprehensive glucose and treatment statistics calculations service.
/// Provides 1:1 functionality with the TypeScript utilities for complete API parity.
/// Computes Time in Range (TIR), glucose distributions, A1C estimates, and treatment metrics
/// from <see cref="Entry"/> and <see cref="Treatment"/> collections.
/// </summary>
/// <seealso cref="IStatisticsService"/>
/// <seealso cref="Entry"/>
/// <seealso cref="Treatment"/>
public partial class StatisticsService(TimeProvider timeProvider) : IStatisticsService
{
    /// <summary>
    /// The low end of the 20-600 mg/dL range the Kovatchev risk scale is constructed over, where
    /// risk reaches 100. A reading below it is clamped to it.
    /// </summary>
    private const double KovatchevFloorMgdl = 20.0;

    private static readonly IEnumerable<DistributionBin> DefaultDistributionBins = new[]
    {
        new DistributionBin
        {
            Range = "<40",
            Min = 0,
            Max = 39,
        },
        new DistributionBin
        {
            Range = "40-50",
            Min = 40,
            Max = 50,
        },
        new DistributionBin
        {
            Range = "50-60",
            Min = 51,
            Max = 60,
        },
        new DistributionBin
        {
            Range = "60-70",
            Min = 61,
            Max = 70,
        },
        new DistributionBin
        {
            Range = "70-80",
            Min = 71,
            Max = 80,
        },
        new DistributionBin
        {
            Range = "80-90",
            Min = 81,
            Max = 90,
        },
        new DistributionBin
        {
            Range = "90-100",
            Min = 91,
            Max = 100,
        },
        new DistributionBin
        {
            Range = "100-110",
            Min = 101,
            Max = 110,
        },
        new DistributionBin
        {
            Range = "110-120",
            Min = 111,
            Max = 120,
        },
        new DistributionBin
        {
            Range = "120-130",
            Min = 121,
            Max = 130,
        },
        new DistributionBin
        {
            Range = "130-140",
            Min = 131,
            Max = 140,
        },
        new DistributionBin
        {
            Range = "140-150",
            Min = 141,
            Max = 150,
        },
        new DistributionBin
        {
            Range = "150-180",
            Min = 151,
            Max = 180,
        },
        new DistributionBin
        {
            Range = "180-250",
            Min = 181,
            Max = 250,
        },
        new DistributionBin
        {
            Range = "250-300",
            Min = 251,
            Max = 300,
        },
        new DistributionBin
        {
            Range = ">300",
            Min = 301,
            Max = 9999,
        },
    };

    #region Modern Glycemic Indicators

    /// <summary>
    /// Calculate Glucose Management Indicator (GMI) - modern replacement for estimated A1c
    /// Based on: Bergenstal RM, et al. Diabetes Care. 2018
    /// Formula: GMI (%) = 3.31 + (0.02392 × mean glucose in mg/dL)
    /// </summary>
    /// <param name="meanGlucose">Mean glucose in mg/dL</param>
    /// <returns>GMI with value, interpretation, and source mean glucose</returns>
    public GlucoseManagementIndicator CalculateGMI(double meanGlucose)
    {
        if (meanGlucose <= 0)
        {
            return new GlucoseManagementIndicator
            {
                Value = 0,
                MeanGlucose = 0,
                Interpretation = GlucoseManagementIndicatorLevel.NonDiabetic,
            };
        }

        // GMI formula: 3.31 + (0.02392 × mean glucose in mg/dL)
        var gmiValue = 3.31 + (0.02392 * meanGlucose);
        gmiValue = ScaledRounding.Round(gmiValue, 1);

        return new GlucoseManagementIndicator
        {
            Value = gmiValue,
            MeanGlucose = meanGlucose,
            Interpretation = GlucoseManagementIndicator.GetInterpretation(gmiValue),
        };
    }

    /// <summary>
    /// Calculate Glycemia Risk Index (GRI) - composite risk score from 0-100
    /// Based on: Klonoff DC, et al. J Diabetes Sci Technol. 2023
    /// Hypo component = VLow% + (0.8 × Low%), Hyper component = VHigh% + (0.5 × High%)
    /// Formula: GRI = (3.0 × Hypo) + (1.6 × Hyper)
    /// </summary>
    /// <param name="timeInRange">Time in range metrics with percentage breakdowns</param>
    /// <returns>GRI with score, zone classification, and component breakdown</returns>
    public GlycemicRiskIndex CalculateGRI(TimeInRangeMetrics timeInRange)
    {
        var percentages = timeInRange.Percentages;

        const double lowWeight = 0.8;
        const double highWeight = 0.5;
        const double hypoWeight = 3.0;
        const double hyperWeight = 1.6;

        var hypoComponent = percentages.VeryLow + (lowWeight * percentages.Low);
        var hyperComponent = percentages.VeryHigh + (highWeight * percentages.High);

        var gri = (hypoWeight * hypoComponent) + (hyperWeight * hyperComponent);

        // Cap at 100
        gri = Math.Min(100, ScaledRounding.Round(gri, 1));

        var zone = gri switch
        {
            <= 20 => GRIZone.A,
            <= 40 => GRIZone.B,
            <= 60 => GRIZone.C,
            <= 80 => GRIZone.D,
            _ => GRIZone.E,
        };

        var interpretation = zone switch
        {
            GRIZone.A => GlycomicRiskInterpretation.Excellent,
            GRIZone.B => GlycomicRiskInterpretation.Good,
            GRIZone.C => GlycomicRiskInterpretation.Moderate,
            GRIZone.D => GlycomicRiskInterpretation.Suboptimal,
            GRIZone.E => GlycomicRiskInterpretation.Poor,
            _ => GlycomicRiskInterpretation.Unknown,
        };

        return new GlycemicRiskIndex
        {
            Score = gri,
            HypoglycemiaComponent = ScaledRounding.Round(hypoComponent, 1),
            HyperglycemiaComponent = ScaledRounding.Round(hyperComponent, 1),
            Zone = zone,
            Interpretation = interpretation,
        };
    }

    /// <summary>
    /// The fewest goals an overall grade is given on. A population whose consensus sets fewer (pregnancy with type 2 or
    /// gestational diabetes) gets no grade: meeting one goal is not a picture of the whole.
    /// </summary>
    public const int MinimumGradedGoals = 3;

    /// <summary>
    /// Assess glucose data against clinical targets for a specific diabetes population
    /// Based on International Consensus on Time in Range (2019) and subsequent updates
    /// </summary>
    /// <remarks>
    /// A metric the data cannot yield is <see cref="TargetStatus.NotAssessed"/>, never a defaulted
    /// zero: every maximum target is met at zero, so a window with no readings would otherwise
    /// report its below-range, above-range and variability targets as met. The time-in-range
    /// targets need a reading (<see cref="BasicGlucoseStats.Count"/>), the CV target a
    /// <see cref="GlucoseAnalytics.GlycemicVariability"/>, and the overall grade every goal the population sets, and
    /// at least <see cref="MinimumGradedGoals"/> of them. The CV is judged as a whole percent, the way the summary
    /// reports print it.
    /// </remarks>
    public ClinicalTargetAssessment AssessAgainstTargets(
        GlucoseAnalytics analytics,
        DiabetesPopulation population = TargetGroups.Default
    )
    {
        var targets = ClinicalTargets.ForPopulation(population);
        TimeInRangePercentages? tir =
            analytics.BasicStats.Count > 0 ? analytics.TimeInRange.Percentages : null;
        var cv = analytics.GlycemicVariability is { } variability
            ? Math.Round(variability.CoefficientOfVariation, MidpointRounding.AwayFromZero)
            : (double?)null;

        var assessment = new ClinicalTargetAssessment
        {
            Population = population,
            Targets = targets,
        };

        assessment.TIRAssessment = AssessMinimumTarget(
            "Time in Range",
            tir?.Target,
            targets.TargetTIR
        );

        assessment.TBRAssessment = AssessMaximumTarget(
            "Time Below Range",
            tir?.BelowRange,
            targets.MaxTBR
        );

        assessment.VeryLowAssessment = AssessMaximumTarget(
            "Time Very Low (<54)",
            tir?.VeryLow,
            targets.MaxTBRVeryLow
        );

        assessment.TARAssessment = AssessMaximumTarget(
            "Time Above Range",
            tir?.AboveRange,
            targets.MaxTAR
        );

        assessment.VeryHighAssessment = AssessMaximumTarget(
            "Time Very High (>250)",
            tir?.VeryHigh,
            targets.MaxTARVeryHigh
        );

        assessment.CVAssessment = AssessMaximumTarget(
            "Coefficient of Variation",
            cv,
            targets.TargetCV
        );

        var assessments = new[]
        {
            assessment.TIRAssessment,
            assessment.TBRAssessment,
            assessment.VeryLowAssessment,
            assessment.TARAssessment,
            assessment.VeryHighAssessment,
            assessment.CVAssessment,
        };

        assessment.TotalTargets = assessments.Count(a => a.TargetValue is not null);
        assessment.TargetsMet = assessments.Count(a => a.Status == TargetStatus.Met);
        assessment.TargetsAssessed = assessments.Count(a => a.Status != TargetStatus.NotAssessed);

        assessment.OverallAssessment = GradeOf(assessment.TargetsMet, assessment.TotalTargets, assessment.TargetsAssessed);

        GenerateActionableInsights(
            assessment,
            tir ?? new TimeInRangePercentages(),
            cv ?? 0
        );

        return assessment;
    }

    internal static ClinicalAssessmentLevel GradeOf(int met, int total, int assessed) =>
        assessed < total || total < MinimumGradedGoals
            ? ClinicalAssessmentLevel.InsufficientData
            : met == total ? ClinicalAssessmentLevel.Excellent
            : met * 3 >= total * 2 ? ClinicalAssessmentLevel.Good
            : met * 3 >= total ? ClinicalAssessmentLevel.NeedsAttention
            : ClinicalAssessmentLevel.NeedsSignificantImprovement;

    private static TargetAssessment NotAssessedTarget(string name, double? target, bool isMaximum) =>
        new()
        {
            MetricName = name,
            TargetValue = target,
            IsMaximumTarget = isMaximum,
            Status = TargetStatus.NotAssessed,
        };

    private TargetAssessment AssessMinimumTarget(string name, double? measured, double? goal)
    {
        if (measured is not { } current || goal is not { } target)
            return NotAssessedTarget(name, goal, isMaximum: false);

        var status =
            current >= target ? TargetStatus.Met
            : current >= target * 0.9 ? TargetStatus.Close
            : TargetStatus.NotMet;

        return new TargetAssessment
        {
            MetricName = name,
            CurrentValue = ScaledRounding.Round(current, 1),
            TargetValue = target,
            IsMaximumTarget = false,
            Status = status,
            DifferenceFromTarget = ScaledRounding.Round(current - target, 1),
            ProgressPercentage =
                target > 0 ? Math.Min(100, ScaledRounding.Round(current / target * 100, 1)) : 0,
        };
    }

    private TargetAssessment AssessMaximumTarget(string name, double? measured, double? goal)
    {
        if (measured is not { } current || goal is not { } target)
            return NotAssessedTarget(name, goal, isMaximum: true);

        var status =
            current <= target ? TargetStatus.Met
            : current <= target * 1.1 ? TargetStatus.Close
            : TargetStatus.NotMet;

        return new TargetAssessment
        {
            MetricName = name,
            CurrentValue = ScaledRounding.Round(current, 1),
            TargetValue = target,
            IsMaximumTarget = true,
            Status = status,
            DifferenceFromTarget = ScaledRounding.Round(current - target, 1),
            ProgressPercentage =
                target > 0
                    ? Math.Max(0, ScaledRounding.Round((1 - (current - target) / target) * 100, 1))
                    : (current == 0 ? 100 : 0),
        };
    }

    private void GenerateActionableInsights(
        ClinicalTargetAssessment assessment,
        TimeInRangePercentages tir,
        double cv
    )
    {
        // Strengths
        if (assessment.TIRAssessment is { Status: TargetStatus.Met, TargetValue: { } tirGoal })
            assessment.Strengths.Add(new LocalizedInsight
            {
                Key = InsightKey.TimeInRangeExcellent,
                Context = new Dictionary<string, double>
                {
                    { "actual", ScaledRounding.Round(tir.Target, 1) },
                    { "target", tirGoal },
                }
            });

        if (assessment.VeryLowAssessment.Status == TargetStatus.Met && tir.VeryLow == 0)
            assessment.Strengths.Add(new LocalizedInsight
            {
                Key = InsightKey.NoSevereHypoglycemia,
                Context = new(),
            });

        if (assessment.CVAssessment.Status == TargetStatus.Met)
            assessment.Strengths.Add(new LocalizedInsight
            {
                Key = InsightKey.VariabilityControlled,
                Context = new Dictionary<string, double> { { "cv", ScaledRounding.Round(cv, 1) } }
            });

        // Priority areas for improvement
        if (assessment.VeryLowAssessment is { Status: TargetStatus.NotMet, TargetValue: { } veryLowGoal })
        {
            assessment.PriorityAreas.Add(new LocalizedInsight
            {
                Key = InsightKey.ReduceSevereHypoglycemia,
                Context = new(),
            });
            assessment.ActionableInsights.Add(new LocalizedInsight
            {
                Key = InsightKey.TimeVeryLow,
                Context = new Dictionary<string, double>
                {
                    { "actual", ScaledRounding.Round(tir.VeryLow, 1) },
                    { "target", veryLowGoal },
                }
            });
        }

        if (assessment.TBRAssessment is { Status: TargetStatus.NotMet, TargetValue: { } belowGoal })
        {
            assessment.PriorityAreas.Add(new LocalizedInsight
            {
                Key = InsightKey.ReduceHypoglycemia,
                Context = new(),
            });
            assessment.ActionableInsights.Add(new LocalizedInsight
            {
                Key = InsightKey.TimeBelowRange,
                Context = new Dictionary<string, double>
                {
                    { "actual", ScaledRounding.Round(tir.VeryLow + tir.Low, 1) },
                    { "target", belowGoal },
                }
            });
        }

        if (assessment.TIRAssessment is { Status: TargetStatus.NotMet, TargetValue: { } tirMissGoal })
        {
            assessment.PriorityAreas.Add(new LocalizedInsight
            {
                Key = InsightKey.IncreaseTIR,
                Context = new(),
            });
            assessment.ActionableInsights.Add(new LocalizedInsight
            {
                Key = InsightKey.TimeInRange,
                Context = new Dictionary<string, double>
                {
                    { "actual", ScaledRounding.Round(tir.Target, 1) },
                    { "target", tirMissGoal },
                }
            });
        }

        if (assessment.VeryHighAssessment is { Status: TargetStatus.NotMet, TargetValue: { } veryHighGoal })
        {
            assessment.PriorityAreas.Add(new LocalizedInsight
            {
                Key = InsightKey.ReduceSevereHyperglycemia,
                Context = new(),
            });
            assessment.ActionableInsights.Add(new LocalizedInsight
            {
                Key = InsightKey.TimeVeryHigh,
                Context = new Dictionary<string, double>
                {
                    { "actual", ScaledRounding.Round(tir.VeryHigh, 1) },
                    { "target", veryHighGoal },
                }
            });
        }

        if (assessment.CVAssessment is { Status: TargetStatus.NotMet, TargetValue: { } cvGoal })
        {
            assessment.PriorityAreas.Add(new LocalizedInsight
            {
                Key = InsightKey.ReduceVariability,
                Context = new(),
            });
            assessment.ActionableInsights.Add(new LocalizedInsight
            {
                Key = InsightKey.Variability,
                Context = new Dictionary<string, double>
                {
                    { "actual", ScaledRounding.Round(cv, 1) },
                    { "target", cvGoal },
                }
            });
        }

        if (assessment.OverallAssessment == ClinicalAssessmentLevel.Excellent)
        {
            assessment.ActionableInsights.Add(new LocalizedInsight
            {
                Key = InsightKey.AllTargetsAchieved,
                Context = new(),
            });
        }
    }

    /// <summary>
    /// Check if there is sufficient data for a valid clinical report
    /// Per international guidelines, minimum 70% data coverage is required
    /// </summary>
    public DataSufficiencyAssessment AssessDataSufficiency(
        IEnumerable<SensorGlucose> entries,
        int days = 14,
        int expectedReadingsPerDay = 288, // 5-minute intervals = 288/day
        TimeZoneInfo? timeZone = null
    )
    {
        var entriesList = entries.ToList();
        var expectedTotal = days * expectedReadingsPerDay;

        if (!entriesList.Any())
        {
            return new DataSufficiencyAssessment
            {
                IsSufficient = false,
                TotalDays = days,
                DaysWithData = 0,
                ExpectedReadings = expectedTotal,
                ActualReadings = 0,
                CompletenessPercentage = 0,
                WarningMessage = "No glucose data available for the selected period.",
                Recommendation = "Ensure your CGM is connected and uploading data.",
            };
        }

        var daysWithData = DaysWithReadings(entriesList, timeZone);
        var actualReadings = entriesList.Count;
        var completeness = expectedTotal > 0 ? (double)actualReadings / expectedTotal * 100 : 0;
        var avgPerDay = daysWithData > 0 ? (double)actualReadings / daysWithData : 0;

        // Calculate longest gap
        var sortedEntries = InTimeOrder(entriesList.Where(e => e.Mills > 0));

        double longestGapHours = 0;
        if (sortedEntries.Count > 1)
        {
            for (int i = 1; i < sortedEntries.Count; i++)
            {
                var gapMs = sortedEntries[i].Mills - sortedEntries[i - 1].Mills;
                var gapHours = gapMs / (1000.0 * 60 * 60);
                if (gapHours > longestGapHours)
                    longestGapHours = gapHours;
            }
        }

        var isSufficient = completeness >= DataSufficiencyAssessment.MinimumCompleteness;

        string warningMessage = "";
        string recommendation = "";

        if (!isSufficient)
        {
            warningMessage =
                $"Data coverage is {completeness:F0}%, below the recommended 70% minimum for reliable analysis.";
            recommendation =
                completeness < 50
                    ? "Consider extending the date range or checking sensor connectivity."
                    : "Results may be less reliable. Try to maintain consistent sensor wear.";
        }
        else if (longestGapHours > 12)
        {
            warningMessage = $"A data gap of {longestGapHours:F1} hours was detected.";
            recommendation = "Large gaps may affect the accuracy of pattern analysis.";
        }

        return new DataSufficiencyAssessment
        {
            IsSufficient = isSufficient,
            TotalDays = days,
            DaysWithData = daysWithData,
            ExpectedReadings = expectedTotal,
            ActualReadings = actualReadings,
            CompletenessPercentage = ScaledRounding.Round(completeness, 1),
            AverageReadingsPerDay = Math.Round(avgPerDay),
            LongestGapHours = ScaledRounding.Round(longestGapHours, 1),
            WarningMessage = warningMessage,
            Recommendation = recommendation,
        };
    }

    /// <summary>
    /// Assess the reliability of a statistics block based on data duration and reading count.
    /// Returns raw facts so the frontend can compose a plain-English reliability message.
    /// Clinical standard: 14 days of data (per Bergenstal et al. / TIR Consensus). A window shorter
    /// than that cannot hold 14 days, so it is measured against its own length.
    /// </summary>
    public StatisticReliability AssessReliability(
        int daysOfData,
        int readingCount,
        int windowDays
    )
    {
        var recommendedMinimumDays = RecommendedMinimumDays(windowDays);
        var meetsReliability = daysOfData >= recommendedMinimumDays && readingCount >= 1;

        return new StatisticReliability
        {
            MeetsReliabilityCriteria = meetsReliability,
            DaysOfData = daysOfData,
            RecommendedMinimumDays = recommendedMinimumDays,
            ReadingCount = readingCount,
        };
    }

    /// <summary>
    /// The days of data a window of <paramref name="windowDays"/> days should hold: its own length, up to
    /// the 14-day clinical standard.
    /// </summary>
    private static int RecommendedMinimumDays(int windowDays) =>
        Math.Clamp(windowDays, 1, ClinicalMinimumDays);

    /// <summary>
    /// Days of data the clinical standard asks of a report, and the window a caller with none is judged against.
    /// </summary>
    public const int ClinicalMinimumDays = 14;

    /// <summary>
    /// The band edges <paramref name="population"/> is judged on: the target range it is graded against, so that its
    /// time in range is measured over the same range its target is a percentage of. The very low and very high
    /// limits, and the 70-140 tight range, are population-independent. A fresh instance on every call.
    /// </summary>
    /// <seealso cref="ClinicalTargets.ForPopulation"/>
    private static GlycemicThresholds ThresholdsOf(DiabetesPopulation population)
    {
        var targets = ClinicalTargets.ForPopulation(population);

        return new GlycemicThresholds
        {
            Low = targets.TargetLow,
            TargetBottom = targets.TargetLow,
            TargetTop = targets.TargetHigh,
            High = targets.TargetHigh,
        };
    }

    /// <summary>
    /// Calculate extended glucose analytics including GMI, GRI, and clinical assessment
    /// </summary>
    public ExtendedGlucoseAnalytics AnalyzeGlucoseDataExtended(
        IEnumerable<SensorGlucose> entries,
        IEnumerable<Bolus> boluses,
        IEnumerable<CarbIntake> carbIntakes,
        int windowDays,
        DateTime? startDate,
        DateTime? endDate,
        DiabetesPopulation population = TargetGroups.Default,
        TimeZoneInfo? timeZone = null
    ) => AnalyzeExtended(entries, boluses, carbIntakes, windowDays, startDate, endDate, population, timeZone, figuresOnly: false);

    public ExtendedGlucoseAnalytics AnalyzeGlucoseFigures(
        IEnumerable<SensorGlucose> entries,
        int windowDays,
        DateTime? startDate,
        DateTime? endDate,
        DiabetesPopulation population,
        TimeZoneInfo? timeZone
    ) => AnalyzeExtended(entries, [], [], windowDays, startDate, endDate, population, timeZone, figuresOnly: true);

    private ExtendedGlucoseAnalytics AnalyzeExtended(
        IEnumerable<SensorGlucose> entries,
        IEnumerable<Bolus> boluses,
        IEnumerable<CarbIntake> carbIntakes,
        int windowDays,
        DateTime? startDate,
        DateTime? endDate,
        DiabetesPopulation population,
        TimeZoneInfo? timeZone,
        bool figuresOnly
    )
    {
        var entriesList = entries.ToList();
        var bolusesList = boluses.ToList();
        var carbIntakesList = carbIntakes.ToList();

        // Get base analytics
        var baseAnalytics = AnalyzeGlucose(
            entriesList,
            bolusesList,
            carbIntakesList,
            windowDays,
            population,
            startDate,
            endDate,
            deviceEvents: null,
            timeZone,
            figuresOnly
        );

        // Calculate GMI
        var gmi = CalculateGMI(baseAnalytics.BasicStats.Mean);

        // Calculate GRI
        var gri = CalculateGRI(baseAnalytics.TimeInRange);

        var clinicalAssessment = figuresOnly ? new ClinicalTargetAssessment() : AssessAgainstTargets(baseAnalytics, population);
        var dataSufficiency = figuresOnly ? new DataSufficiencyAssessment() : AssessDataSufficiency(entriesList, windowDays, timeZone: timeZone);

        TreatmentSummary? treatmentSummary = null;
        if (bolusesList.Any() || carbIntakesList.Any())
        {
            treatmentSummary = CalculateTreatmentSummary(bolusesList, carbIntakesList, dayCount: windowDays);
        }

        // Propagate reliability from base analytics to GMI
        gmi.Reliability = baseAnalytics.Reliability;

        return new ExtendedGlucoseAnalytics
        {
            // Base analytics properties
            Time = baseAnalytics.Time,
            BasicStats = baseAnalytics.BasicStats,
            TimeInRange = baseAnalytics.TimeInRange,
            GlycemicVariability = baseAnalytics.GlycemicVariability,
            DataQuality = baseAnalytics.DataQuality,
            Reliability = baseAnalytics.Reliability,

            // Extended metrics
            GMI = gmi,
            GRI = gri,
            ClinicalAssessment = clinicalAssessment,
            DataSufficiency = dataSufficiency,
            TreatmentSummary = treatmentSummary,
        };
    }

    #endregion

    #region Basic Statistics

    /// <summary>
    /// Calculate basic glucose statistics from glucose values
    /// </summary>
    /// <param name="glucoseValues">Collection of glucose values in mg/dL</param>
    /// <returns>Basic glucose statistics including mean, median, percentiles, etc.</returns>
    public BasicGlucoseStats CalculateBasicStats(IEnumerable<double> glucoseValues)
    {
        var values = glucoseValues.Where(IsPlausibleReading).ToList();

        if (!values.Any())
        {
            return new BasicGlucoseStats
            {
                Count = 0,
                Mean = 0,
                Median = 0,
                Min = 0,
                Max = 0,
                StandardDeviation = 0,
                Percentiles = new GlucosePercentiles(),
            };
        }

        var sorted = GlucoseStatistics.Ascending(values);
        var count = values.Count;
        var mean = CalculateMean(values);

        var median = GlucoseStatistics.Median(sorted);
        var min = sorted[0];
        var max = sorted[count - 1];
        var standardDeviation = GlucoseStatistics.StandardDeviation(values, mean);

        // Percentiles
        var percentiles = new GlucosePercentiles
        {
            P5 = CalculatePercentile(sorted, 5),
            P10 = CalculatePercentile(sorted, 10),
            P25 = CalculatePercentile(sorted, 25),
            P50 = median,
            P75 = CalculatePercentile(sorted, 75),
            P90 = CalculatePercentile(sorted, 90),
            P95 = CalculatePercentile(sorted, 95),
        };

        return new BasicGlucoseStats
        {
            Count = count,
            Mean = ScaledRounding.Round(mean, 1),
            Median = median,
            Min = min,
            Max = max,
            StandardDeviation = ScaledRounding.Round(standardDeviation, 1),
            Percentiles = percentiles,
        };
    }

    /// <inheritdoc/>
    public BasicGlucoseStats CalculateBasicStats(IReadOnlyCollection<SensorGlucose> readings)
    {
        var stats = CalculateBasicStats(ExtractGlucoseValues(readings));
        stats.MinOutsideSensorRange = readings.SideAt(stats.Min);
        stats.MaxOutsideSensorRange = readings.SideAt(stats.Max);
        stats.Percentiles.OutsideSensorRange = GlucoseStatistics.PercentileSides(
            readings.Where(IsPlausibleReading).Select(r => (r.Mgdl, r.OutsideSensorRange)));
        return stats;
    }

    /// <summary>
    /// Calculate the mean (average) of a collection of values
    /// </summary>
    /// <param name="values">Collection of numeric values</param>
    /// <returns>Mean value rounded to one decimal place</returns>
    public double CalculateMean(IList<double> values)
    {
        if (values.Count == 0)
            return 0;

        var sum = values.Sum();
        return ScaledRounding.Round(sum / values.Count, 1);
    }

    /// <summary>
    /// Calculate a specific percentile from a sorted array of values
    /// </summary>
    /// <param name="sortedValues">Pre-sorted collection of values</param>
    /// <param name="percentile">Percentile to calculate (0-100)</param>
    /// <returns>Value at the specified percentile</returns>
    public double CalculatePercentile(IList<double> sortedValues, double percentile) =>
        GlucoseStatistics.Percentile(sortedValues, percentile);

    /// <summary>
    /// Extract glucose values from entries
    /// </summary>
    /// <param name="entries">Collection of glucose entries</param>
    /// <returns>Collection of glucose values in mg/dL</returns>
    public IEnumerable<double> ExtractGlucoseValues(IEnumerable<SensorGlucose> entries)
    {
        return entries.Where(IsPlausibleReading).Select(entry => entry.Mgdl);
    }

    private static bool IsPlausibleReading(SensorGlucose entry) => IsPlausibleReading(entry.Mgdl);

    private static bool IsPlausibleReading(double mgdl) => GlucoseStatistics.IsPlausibleReading(mgdl);

    #endregion

    #region Glycemic Variability

    /// <summary>
    /// Calculate comprehensive glycemic variability metrics
    /// </summary>
    /// <param name="values">Collection of glucose values</param>
    /// <param name="entries">Collection of glucose entries with timestamps</param>
    /// <param name="timeZone">Tenant zone that bounds the days of <see cref="CalculateADRR"/>.</param>
    /// <returns>
    /// Comprehensive glycemic variability metrics, or null for fewer than two plausible readings.
    /// A metric whose own floor is higher is null below it: for most of them 0 is the best value there is. Values
    /// and entries that are not plausible readings are dropped first: a zero mean makes the coefficient of
    /// variation NaN, and a non-positive value makes the log-based risk metrics non-finite.
    /// </returns>
    public GlycemicVariability? CalculateGlycemicVariability(
        IEnumerable<double> values,
        IEnumerable<SensorGlucose> entries,
        TimeZoneInfo? timeZone
    )
    {
        var valuesList = values.Where(IsPlausibleReading).ToList();
        var entriesList = entries.Where(IsPlausibleReading).ToList();

        if (CalculateSpread(valuesList) is not { } spread)
            return null;

        var mean = valuesList.Average();

        // CONGA, the lability index, GVI and the fluctuation figures compare readings in time, and would
        // count the step between two sources' readings of one moment as a change of glucose.
        var instants = GlucoseCadence.Instants(InTimeOrder(entriesList.Where(e => e.Mills > 0)), Consensus);

        var mage = CalculateMAGE(valuesList);
        var conga = CalculateCONGA(instants, hours: 2);
        var adrr = CalculateADRR(entriesList, timeZone);
        var labilityIndex = CalculateLabilityIndex(instants);
        var jIndex = CalculateJIndex(valuesList, mean);
        var hbgi = CalculateHBGI(valuesList);
        var lbgi = CalculateLBGI(valuesList);
        var gvi = CalculateGVI(instants);
        double? pgs = gvi is { } index
            ? CalculatePGS(CalculateTimeInRange(entriesList).Percentages.Target, index, mean)
            : null;

        // Calculate Mean Total Daily Change and Time in Fluctuation
        var (meanTotalDailyChange, timeInFluctuation) = CalculateFluctuationMetrics(instants);

        return new GlycemicVariability
        {
            CoefficientOfVariation = spread.CoefficientOfVariation,
            StandardDeviation = spread.StandardDeviation,
            MeanAmplitudeGlycemicExcursions = Rounded(mage, 1),
            ContinuousOverlappingNetGlycemicAction = Rounded(conga, 1),
            AverageDailyRiskRange = Rounded(adrr, 1),
            LabilityIndex = Rounded(labilityIndex, 1),
            JIndex = ScaledRounding.Round(jIndex, 1),
            HighBloodGlucoseIndex = ScaledRounding.Round(hbgi, 2),
            LowBloodGlucoseIndex = ScaledRounding.Round(lbgi, 2),
            GlycemicVariabilityIndex = Rounded(gvi, 2),
            PatientGlycemicStatus = Rounded(pgs, 1),
            EstimatedA1c = CalculateEstimatedA1C(mean),
            Gmi = CalculateGMI(mean),
            MeanTotalDailyChange = Rounded(meanTotalDailyChange, 0),
            TimeInFluctuation = Rounded(timeInFluctuation, 1),
        };
    }

    private static double? Rounded(double? value, int digits) =>
        value is { } number ? ScaledRounding.Round(number, digits) : null;

    /// <summary>
    /// The coefficient of variation and standard deviation of the plausible readings among <paramref name="values"/>,
    /// each to one place, and none of the other metrics of <see cref="CalculateGlycemicVariability"/>, whose floor of two
    /// readings they share. Null below it.
    /// </summary>
    private static GlycemicVariability? CalculateSpread(IEnumerable<double> values)
    {
        var plausible = values.Where(IsPlausibleReading).ToList();
        if (plausible.Count < 2)
            return null;

        var mean = plausible.Average();
        var standardDeviation = GlucoseStatistics.StandardDeviation(plausible, mean);
        return new GlycemicVariability
        {
            CoefficientOfVariation = ScaledRounding.Round(standardDeviation / mean * 100, 1),
            StandardDeviation = ScaledRounding.Round(standardDeviation, 1),
        };
    }

    /// <summary>
    /// The shortest time from first to last reading that counts as a day. A whole day spans less than 24 hours: 22 hours
    /// and 45 minutes for readings 15 minutes apart on the day the clock goes forward.
    /// </summary>
    private const double DailyChangeFloorMs = 22 * 3_600_000d;

    /// <summary>
    /// Mean total daily change: the sum of the changes from moment to moment, per day. Null when the readings span
    /// less than <see cref="DailyChangeFloorMs"/>.
    /// Time in fluctuation: the share of the steps of at most 6 minutes that change by more than 15 mg/dL. Null without
    /// such a step.
    /// </summary>
    /// <param name="instants">One reading per moment, in time order</param>
    private static (double? MeanTotalDailyChange, double? TimeInFluctuation) CalculateFluctuationMetrics(
        List<SensorGlucose> instants
    )
    {
        if (instants.Count < 2)
        {
            return (null, null);
        }

        double totalChange = 0;
        int fluctuationCount = 0;
        int closeSteps = 0;

        for (int i = 1; i < instants.Count; i++)
        {
            var prev = instants[i - 1];
            var curr = instants[i];

            var prevGlucose = prev.Mgdl;
            var currGlucose = curr.Mgdl;
            var glucoseDiff = Math.Abs(currGlucose - prevGlucose);

            totalChange += glucoseDiff;

            if (curr.Mills - prev.Mills <= 6 * 60 * 1000)
            {
                closeSteps++;
                if (glucoseDiff > 15)
                    fluctuationCount++;
            }
        }

        double span = instants[^1].Mills - instants[0].Mills;

        return (
            span < DailyChangeFloorMs ? null : totalChange / Math.Max(1, span / (24.0 * 3_600_000)),
            closeSteps == 0 ? null : fluctuationCount / (double)closeSteps * 100);
    }

    /// <summary>
    /// Calculate estimated A1C from average glucose using the formula: A1C = (average glucose + 46.7) / 28.7
    /// </summary>
    /// <param name="averageGlucose">Average glucose in mg/dL</param>
    /// <returns>Estimated A1C percentage</returns>
    public double CalculateEstimatedA1C(double averageGlucose) =>
        GlucoseStatistics.EstimatedA1C(averageGlucose);

    /// <summary>
    /// Calculate MAGE (Mean Amplitude of Glycemic Excursions)
    /// Average of all glycemic excursions (except excursion having value less than 1 SD from mean glucose) in a 24 h time period
    /// </summary>
    /// <param name="values">Collection of glucose values</param>
    /// <returns>MAGE value, or null for fewer than three values or when no excursion counts</returns>
    public double? CalculateMAGE(IEnumerable<double> values)
    {
        var valuesList = values.ToList();
        if (valuesList.Count < 3)
            return null;

        var sd = GlucoseStatistics.StandardDeviation(valuesList);

        var excursions = new List<double>();
        string? currentDirection = null;
        var lastTurningPoint = valuesList[0];

        for (int i = 1; i < valuesList.Count; i++)
        {
            var diff = valuesList[i] - valuesList[i - 1];
            var newDirection =
                diff > 0 ? "up"
                : diff < 0 ? "down"
                : currentDirection;

            if (newDirection != currentDirection && currentDirection != null)
            {
                var excursion = Math.Abs(valuesList[i - 1] - lastTurningPoint);
                if (excursion > sd)
                {
                    excursions.Add(excursion);
                }
                lastTurningPoint = valuesList[i - 1];
            }

            currentDirection = newDirection;
        }

        return excursions.Count == 0 ? null : excursions.Average();
    }

    /// <summary>
    /// Continuous overlapping net glycemic action (McDonnell et al., Diabetes Technol Ther 2005;7:253): the standard
    /// deviation of the differences between readings <paramref name="hours"/> apart, null for fewer than two such pairs.
    /// The partner of a reading is the one nearest to that lag, within half of
    /// <see cref="GlucoseCadence.DefaultCadenceMinutes"/>, so a reading whose partner is lost in a gap is left out.
    /// </summary>
    private static double? CalculateCONGA(List<SensorGlucose> readings, int hours)
    {
        const double toleranceMs = GlucoseCadence.DefaultCadenceMinutes / 2 * 60_000;
        var lagMs = hours * 3_600_000L;

        var differences = new List<double>();
        var partner = 0;
        foreach (var reading in readings)
        {
            var target = reading.Mills + lagMs;
            while (partner + 1 < readings.Count
                && Math.Abs(readings[partner + 1].Mills - target) < Math.Abs(readings[partner].Mills - target))
            {
                partner++;
            }

            if (Math.Abs(readings[partner].Mills - target) <= toleranceMs)
                differences.Add(readings[partner].Mgdl - reading.Mgdl);
        }

        return differences.Count < 2 ? null : GlucoseStatistics.StandardDeviation(differences);
    }

    /// <summary>
    /// Days holding a reading: tenant-local when the zone resolved, else UTC days.
    /// </summary>
    private static int DaysWithReadings(IEnumerable<SensorGlucose> entries, TimeZoneInfo? timeZone) =>
        entries
            .Where(e => e.Mills > 0)
            .Select(e => timeZone is null
                ? LocalSlotBinning.UtcDay(e.Mills)
                : LocalSlotBinning.LocalDay(e.Mills, timeZone))
            .Distinct()
            .Count();

    /// <summary>
    /// Average Daily Risk Range (Kovatchev et al., Diabetes Care 2006;29:2433): for each tenant-local
    /// day, the largest hypoglycaemic risk plus the largest hyperglycaemic risk, averaged over every
    /// day with at least one plausible reading, null when there is no such day. Each day contributes
    /// its own extremes, so a different day boundary changes the figure: null without a zone.
    /// </summary>
    /// <param name="entries">Glucose entries with timestamps.</param>
    /// <param name="timeZone">Tenant zone the days are bounded in.</param>
    public double? CalculateADRR(IEnumerable<SensorGlucose> entries, TimeZoneInfo? timeZone)
    {
        if (timeZone is not { } tz)
            return null;

        var dailyRanges = entries
            .Where(entry => entry.Mills > 0 && IsPlausibleReading(entry))
            .GroupBy(entry => LocalSlotBinning.LocalDay(entry.Mills, tz))
            .Select(day =>
                day.Max(entry => KovatchevSidedRisk(entry.Mgdl, keepPositive: false))
                + day.Max(entry => KovatchevSidedRisk(entry.Mgdl, keepPositive: true)))
            .ToList();

        return dailyRanges.Count == 0 ? null : dailyRanges.Average();
    }

    /// <summary>
    /// Calculate Lability Index
    /// </summary>
    /// <param name="instants">One reading per moment, in time order</param>
    /// <returns>Lability Index value, or null for fewer than two moments</returns>
    private static double? CalculateLabilityIndex(List<SensorGlucose> instants)
    {
        if (instants.Count < 2)
            return null;

        double totalChange = 0;
        for (int i = 1; i < instants.Count; i++)
        {
            var prev = instants[i - 1].Mgdl;
            var curr = instants[i].Mgdl;
            totalChange += Math.Pow(curr - prev, 2);
        }

        return Math.Sqrt(totalChange / (instants.Count - 1));
    }

    /// <summary>
    /// J-Index (Wojcicki, Horm Metab Res 1995;27:41): <c>0.001 * (mean + SD)^2</c> in mg/dL.
    /// </summary>
    /// <param name="values">Collection of glucose values</param>
    /// <param name="mean">Mean glucose value</param>
    /// <returns>J-Index value, or 0 if no data</returns>
    public double CalculateJIndex(IEnumerable<double> values, double mean)
    {
        var valuesList = values.ToList();
        if (valuesList.Count == 0)
            return 0;

        var sd = GlucoseStatistics.StandardDeviation(valuesList, mean);
        return 0.001 * Math.Pow(mean + sd, 2);
    }

    /// <summary>
    /// Calculate HBGI (High Blood Glucose Index)
    /// Risk index for hyperglycemia based on Kovatchev et al. methodology
    /// Low (HBGI &lt;= 4.5), Moderate (4.5 &lt; HBGI &lt;= 9.0), and High (HBGI &gt; 9.0)
    /// </summary>
    /// <param name="values">Collection of glucose values</param>
    /// <returns>HBGI value</returns>
    public double CalculateHBGI(IEnumerable<double> values) =>
        KovatchevRisk(values, keepPositive: true);

    /// <summary>
    /// Calculate LBGI (Low Blood Glucose Index)
    /// Risk index for hypoglycemia based on Kovatchev et al. methodology
    /// Minimal (LBGI &lt;= 1.1), Low (1.1 &lt; LBGI &lt;= 2.5), Moderate (2.5 &lt; LBGI &lt;= 5), and High (LBGI &gt; 5.0)
    /// </summary>
    /// <param name="values">Collection of glucose values</param>
    /// <returns>LBGI value</returns>
    public double CalculateLBGI(IEnumerable<double> values) =>
        KovatchevRisk(values, keepPositive: false);

    /// <summary>
    /// Mean of the Kovatchev risk transform over <paramref name="values"/> in mg/dL, counting only
    /// the readings whose <c>f(BG)</c> falls on one side of zero: the hyperglycaemic side when
    /// <paramref name="keepPositive"/>, the hypoglycaemic side otherwise. Zero for an empty series.
    /// </summary>
    /// <remarks>
    /// The transform (Kovatchev et al., Diabetes Care 1997;20:1655) is published in a mg/dL form,
    /// <c>f(BG) = 1.509 * ((ln BG)^1.084 - 5.381)</c>, and an equivalent mmol/L form,
    /// <c>f(BG) = 1.794 * ((ln BG)^1.026 - 1.861)</c>. Risk is <c>10 * f(BG)^2</c>, symmetric
    /// about 112.5 mg/dL and reaching 100 at each end of 20-600 mg/dL, which is the scale the
    /// published bands (LBGI above 5, HBGI above 9) are calibrated against. The two forms are not
    /// interchangeable term by term: a mg/dL exponent over a mmol/L argument is neither, and
    /// understates risk by more than half.
    /// </remarks>
    /// <seealso cref="KovatchevFloorMgdl"/>
    private static double KovatchevRisk(IEnumerable<double> values, bool keepPositive)
    {
        var valuesList = values.ToList();
        if (valuesList.Count == 0)
            return 0;

        return valuesList.Sum(glucose => KovatchevSidedRisk(glucose, keepPositive)) / valuesList.Count;
    }

    /// <summary>
    /// The risk <c>10 * f(BG)^2</c> of one reading in mg/dL when its <c>f(BG)</c> falls on the side
    /// <paramref name="keepPositive"/> names, else zero. See <see cref="KovatchevRisk"/>.
    /// </summary>
    private static double KovatchevSidedRisk(double glucose, bool keepPositive)
    {
        var logBG = Math.Log(Math.Max(glucose, KovatchevFloorMgdl));
        var fBG = 1.509 * (Math.Pow(logBG, 1.084) - 5.381);

        var onSide = keepPositive ? fBG > 0 : fBG < 0;
        return onSide ? 10 * Math.Pow(fBG, 2) : 0;
    }

    /// <summary>
    /// Calculate GVI (Glycemic Variability Index)
    /// Measures the distance traveled by the glucose line if stretched out
    /// GVI = 1.0-1.2: low variability (non-diabetic), GVI = 1.2-1.5: modest variability, GVI > 1.5: high glycemic variability
    /// </summary>
    /// <param name="instants">One reading per moment, in time order</param>
    /// <returns>GVI value, or null when no pair of moments is close enough together to measure</returns>
    private static double? CalculateGVI(List<SensorGlucose> instants)
    {
        double actualDistance = 0;
        double idealTime = 0;

        for (int i = 0; i < instants.Count - 1; i++)
        {
            var currentEntry = instants[i];
            var nextEntry = instants[i + 1];

            var currentValue = currentEntry.Mgdl;
            var nextValue = nextEntry.Mgdl;

            var currentTime = currentEntry.Mills;
            var nextTime = nextEntry.Mills;

            var timeDelta = (nextTime - currentTime) / (1000.0 * 60); // Convert to minutes

            if (timeDelta > GlucoseCadence.MaxCadenceEvidenceMinutes)
                continue;

            var glucoseDelta = Math.Abs(nextValue - currentValue);
            var distance = Math.Sqrt(Math.Pow(timeDelta, 2) + Math.Pow(glucoseDelta, 2));
            actualDistance += distance;
            idealTime += timeDelta;
        }

        if (idealTime == 0)
            return null;

        var idealDistance = idealTime;
        return actualDistance / idealDistance;
    }

    /// <summary>
    /// Calculate PGS (Patient Glycemic Status)
    /// Combines GVI + mean glucose + percentage of time in range
    /// PGS ≤ 35: excellent glycemic status (non-diabetic), 35-100: good, 100-150: poor, >150: very poor
    /// </summary>
    /// <param name="timeInRangePercent">
    /// Percentage of covered time in the target range, as <see cref="CalculateTimeInRange"/> reports it
    /// </param>
    /// <param name="gvi">Glycemic Variability Index</param>
    /// <param name="meanGlucose">Mean glucose value</param>
    /// <returns>PGS value</returns>
    public double CalculatePGS(double timeInRangePercent, double gvi, double meanGlucose) =>
        gvi * meanGlucose * (1 - timeInRangePercent / 100);

    #endregion

    #region Time in Range

    /// <summary>
    /// The zones the per-range statistics partition on, which are not <see cref="ExcludingZone"/>:
    /// <see cref="Low"/> is everything below <c>Low</c>, so it holds the very-low readings as well,
    /// and <see cref="High"/> is everything above <c>TargetTop</c>.
    /// </summary>
    private enum RangeStatZone
    {
        Low,
        High,
        Target,
    }

    private static GlucoseZoneScale RangeStatZones(GlycemicThresholds thresholds) =>
        new(
            GlucoseZoneBound.Under(thresholds.Low),
            GlucoseZoneBound.Over(thresholds.TargetTop)
        );

    /// <summary>
    /// The per-hour consensus bands: the edges of a population (<see cref="ThresholdsOf"/>), never a tenant's own
    /// range, with each edge on the side <see cref="CalculateTimeInRange"/> puts it (the target and
    /// tight-target bands closed), and the target band split at the tight-target top so the six
    /// partition the hour.
    /// </summary>
    private enum HourlyBand
    {
        VeryLow,
        Low,
        TightTarget,
        AboveTightTarget,
        High,
        VeryHigh,
    }

    private static readonly GlycemicThresholds Consensus = ThresholdsOf(TargetGroups.Default);

    /// <inheritdoc/>
    public GlycemicThresholds HourlyBandThresholds(DiabetesPopulation population) => ThresholdsOf(population);

    private static GlycemicThresholds CopyOf(GlycemicThresholds source) =>
        new()
        {
            VeryLow = source.VeryLow,
            Low = source.Low,
            TargetBottom = source.TargetBottom,
            TargetTop = source.TargetTop,
            TightTargetBottom = source.TightTargetBottom,
            TightTargetTop = source.TightTargetTop,
            High = source.High,
            VeryHigh = source.VeryHigh,
        };

    /// <summary>The widest UTC offset any zone uses; a recorded offset beyond it is treated as none.</summary>
    private const int MaxUtcOffsetMinutes = 14 * 60;

    private static readonly GlucoseZoneScale HourlyBands = HourlyBandScale(Consensus);

    private static GlucoseZoneScale HourlyBandScale(GlycemicThresholds consensus) =>
        new(
            GlucoseZoneBound.Under(consensus.VeryLow),
            GlucoseZoneBound.Under(consensus.Low),
            GlucoseZoneBound.UpTo(consensus.TightTargetTop),
            GlucoseZoneBound.UpTo(consensus.TargetTop),
            GlucoseZoneBound.UpTo(consensus.VeryHigh)
        );

    /// <summary>
    /// Calculate time in range metrics
    /// </summary>
    /// <param name="entries">Collection of glucose entries</param>
    /// <param name="thresholds">Glycemic thresholds (optional, uses defaults if not provided)</param>
    /// <returns>Time in range metrics including percentages, durations, and episodes</returns>
    public TimeInRangeMetrics CalculateTimeInRange(
        IEnumerable<SensorGlucose> entries,
        GlycemicThresholds? thresholds = null
    ) => TimeInRangeOverCoverage(entries, thresholds).Metrics;

    /// <summary>
    /// <see cref="CalculateTimeInRange"/> with the minutes the readings cover, the denominator of
    /// its percentages, for a caller that combines several windows.
    /// </summary>
    private (TimeInRangeMetrics Metrics, double CoveredMinutes) TimeInRangeOverCoverage(
        IEnumerable<SensorGlucose> entries,
        GlycemicThresholds? thresholds = null
    )
    {
        thresholds ??= new GlycemicThresholds();

        // Filtered on the same predicate as the values, so entry i is the reading value i came
        // from and the minutes derived from the entry timestamps line up with it.
        var entriesList = InTimeOrder(entries.Where(IsPlausibleReading));

        // Every figure here counts instants: readings two uploaders posted of one moment were never
        // two readings, so each instant counts once, as the reading GlucoseCadence.Instants
        // chooses for it.
        var instants = GlucoseCadence.Instants(entriesList, thresholds);
        var glucoseValues = instants.Select(reading => reading.Mgdl).ToList();
        var totalReadings = glucoseValues.Count;

        if (totalReadings == 0)
        {
            return (new TimeInRangeMetrics
            {
                Thresholds = CopyOf(thresholds),
                Percentages = new TimeInRangePercentages(),
                Durations = new TimeInRangeDurations(),
                Episodes = new TimeInRangeEpisodes(),
                RangeStats = new TimeInRangeDetailedStats(),
                AverageDailyMinutes = new AverageDailyMinutes(),
                AverageDailyEpisodes = new AverageDailyEpisodes(),
            }, 0);
        }

        // The target and tight-target bands overlap each other, and overlap the excluding zones
        // whenever Low and TargetBottom are configured apart, so they are counted alongside the
        // scale rather than read off it.
        var zones = GlucoseStatistics.ExcludingZones(thresholds);
        var zoneMinutes = new double[zones.ZoneCount];
        double targetMinutes = 0, tightTargetMinutes = 0;
        double belowSensorMinutes = 0, aboveSensorMinutes = 0;
        var (instantMinutes, _) = GlucoseCadence.ReadingMinutes(instants);
        for (var i = 0; i < totalReadings; i++)
        {
            var v = glucoseValues[i];
            var minutes = instantMinutes[i];

            zoneMinutes[zones.Classify(v)] += minutes;
            if (v >= thresholds.TargetBottom && v <= thresholds.TargetTop)
                targetMinutes += minutes;
            if (v >= thresholds.TightTargetBottom && v <= thresholds.TightTargetTop)
                tightTargetMinutes += minutes;
            if (instants[i].OutsideSensorRange is { } side)
            {
                if (side == SensorRangeSide.Below)
                    belowSensorMinutes += minutes;
                else
                    aboveSensorMinutes += minutes;
            }
        }

        var durations = new TimeInRangeDurations
        {
            VeryLow = zoneMinutes[(int)ExcludingZone.VeryLow],
            Low = zoneMinutes[(int)ExcludingZone.Low],
            Target = targetMinutes,
            TightTarget = tightTargetMinutes,
            High = zoneMinutes[(int)ExcludingZone.High],
            VeryHigh = zoneMinutes[(int)ExcludingZone.VeryHigh],
            AboveRange =
                zoneMinutes[(int)ExcludingZone.High] + zoneMinutes[(int)ExcludingZone.VeryHigh],
            BelowRange =
                zoneMinutes[(int)ExcludingZone.Low] + zoneMinutes[(int)ExcludingZone.VeryLow],
        };

        var episodes = CalculateEpisodes(entriesList, thresholds);
        var coveredMinutes = instantMinutes.Sum();
        var coveredDays = coveredMinutes / 1440.0;

        var percentages = new TimeInRangePercentages
        {
            VeryLow = GlucoseCadence.PercentOfCovered(durations.VeryLow, coveredMinutes),
            Low = GlucoseCadence.PercentOfCovered(durations.Low, coveredMinutes),
            Target = GlucoseCadence.PercentOfCovered(durations.Target, coveredMinutes),
            TightTarget = GlucoseCadence.PercentOfCovered(durations.TightTarget, coveredMinutes),
            High = GlucoseCadence.PercentOfCovered(durations.High, coveredMinutes),
            VeryHigh = GlucoseCadence.PercentOfCovered(durations.VeryHigh, coveredMinutes),
        };

        // Calculate per-range detailed statistics
        var rangeZones = RangeStatZones(thresholds);
        var lowValues = new List<double>();
        var targetValues = new List<double>();
        var highValues = new List<double>();
        double lowMinutes = 0, highMinutes = 0;
        for (var i = 0; i < totalReadings; i++)
        {
            var v = glucoseValues[i];
            switch ((RangeStatZone)rangeZones.Classify(v))
            {
                case RangeStatZone.Low:
                    lowValues.Add(v);
                    lowMinutes += instantMinutes[i];
                    break;
                case RangeStatZone.High:
                    highValues.Add(v);
                    highMinutes += instantMinutes[i];
                    break;
            }

            if (v >= thresholds.TargetBottom && v <= thresholds.TargetTop) targetValues.Add(v);
        }

        var rangeStats = new TimeInRangeDetailedStats
        {
            Low = CalculateRangeMetrics("Low", lowValues, lowMinutes, coveredMinutes),
            Target = CalculateRangeMetrics("In Range", targetValues, targetMinutes, coveredMinutes),
            High = CalculateRangeMetrics("High", highValues, highMinutes, coveredMinutes),
        };

        return (new TimeInRangeMetrics
        {
            Thresholds = CopyOf(thresholds),
            Percentages = percentages,
            Durations = durations,
            Episodes = episodes,
            RangeStats = rangeStats,
            AverageDailyMinutes = AverageDailyMinutesFrom(durations, coveredDays),
            AverageDailyEpisodes = AverageDailyEpisodesFrom(episodes, coveredDays),
            OutsideSensorRange = SensorRangeShare.Of(belowSensorMinutes, aboveSensorMinutes, coveredMinutes),
        }, coveredMinutes);
    }

    private static AverageDailyEpisodes AverageDailyEpisodesFrom(
        TimeInRangeEpisodes episodes,
        double coveredDays
    )
    {
        double PerDay(int count) => coveredDays > 0 ? count / coveredDays : 0;

        return new AverageDailyEpisodes
        {
            VeryLow = PerDay(episodes.VeryLow),
            Low = PerDay(episodes.Low),
            High = PerDay(episodes.High),
            VeryHigh = PerDay(episodes.VeryHigh),
            AboveRange = PerDay(episodes.AboveRange),
            BelowRange = PerDay(episodes.BelowRange),
        };
    }

    private static AverageDailyMinutes AverageDailyMinutesFrom(
        TimeInRangeDurations durations,
        double coveredDays
    )
    {
        double PerDay(double minutes) => coveredDays > 0 ? minutes / coveredDays : 0;

        return new AverageDailyMinutes
        {
            Target = PerDay(durations.Target),
            Low = PerDay(durations.BelowRange),
            High = PerDay(durations.AboveRange),
        };
    }

    /// <inheritdoc/>
    public PersonalRangeTimeInRange? CalculatePersonalRangeTime(
        IEnumerable<SensorGlucose> entries,
        List<TargetRangeEntry> scheduleEntries,
        TimeZoneInfo? tenantTimeZone
    )
    {
        if (scheduleEntries.Count == 0)
            return null;

        var isFlat = scheduleEntries.Count == 1;
        if (tenantTimeZone is null && !isFlat)
            return null;

        // The active entry is a pure function of local minute-of-day (entry times are HH:mm),
        // so each of the at-most-1440 minutes is resolved once instead of per reading.
        var rangeByMinute = new (double Low, double High)?[1440];

        (double Low, double High) RangeAt(SensorGlucose reading)
        {
            var minute = isFlat
                ? 0
                : ScheduleShift.SecondOfDayAt(reading.Mills, tenantTimeZone, 0) / 60;
            return rangeByMinute[minute] ??= ScheduleResolution
                .FindRangeAtTime(scheduleEntries, minute * 60)!
                .Value;
        }

        var readings = GlucoseCadence.Instants(
            InTimeOrder(entries.Where(IsPlausibleReading)),
            reading => RangeAt(reading) switch
            {
                var range when reading.Mgdl < range.Low => RangeSide.Below,
                var range when reading.Mgdl > range.High => RangeSide.Above,
                _ => RangeSide.Within,
            });
        var (readingMinutes, _) = GlucoseCadence.ReadingMinutes(readings);

        double below = 0, within = 0, above = 0;
        for (var i = 0; i < readings.Count; i++)
        {
            var reading = readings[i];
            var range = RangeAt(reading);

            if (reading.Mgdl < range.Low) below += readingMinutes[i];
            else if (reading.Mgdl > range.High) above += readingMinutes[i];
            else within += readingMinutes[i];
        }

        var total = below + within + above;
        if (total == 0)
            return null;

        return new PersonalRangeTimeInRange
        {
            BelowRangePercent = GlucoseCadence.PercentOfCovered(below, total),
            InRangePercent = GlucoseCadence.PercentOfCovered(within, total),
            AboveRangePercent = GlucoseCadence.PercentOfCovered(above, total),
            Entries = scheduleEntries,
        };
    }

    /// <summary>
    /// Calculate PeriodMetrics for a specific glucose range
    /// </summary>
    private PeriodMetrics CalculateRangeMetrics(
        string rangeName,
        List<double> values,
        double rangeMinutes,
        double coveredMinutes
    )
    {
        if (values.Count == 0)
        {
            return new PeriodMetrics { PeriodName = rangeName };
        }

        var mean = values.Average();
        var median = GlucoseStatistics.Median(GlucoseStatistics.Ascending(values));
        var stdDev = GlucoseStatistics.StandardDeviation(values, mean);

        return new PeriodMetrics
        {
            PeriodName = rangeName,
            ReadingCount = values.Count,
            Mean = ScaledRounding.Round(mean, 1),
            Median = ScaledRounding.Round(median, 1),
            StandardDeviation = ScaledRounding.Round(stdDev, 1),
            TimeInRange = ScaledRounding.Round(GlucoseCadence.PercentOfCovered(rangeMinutes, coveredMinutes), 1),
            Min = values.Min(),
            Max = values.Max(),
        };
    }

    private static TimeInRangeEpisodes CalculateEpisodes(
        IList<SensorGlucose> sortedEntries,
        GlycemicThresholds thresholds
    )
    {
        var episodes = GlucoseEpisodeDetector.Detect(sortedEntries, thresholds);
        return new TimeInRangeEpisodes
        {
            VeryLow = episodes.Count(e => e.BelowRange && e.Severe),
            Low = episodes.Count(e => e.BelowRange && !e.Severe),
            High = episodes.Count(e => !e.BelowRange && !e.Severe),
            VeryHigh = episodes.Count(e => !e.BelowRange && e.Severe),
            AboveRange = episodes.Count(e => !e.BelowRange),
            BelowRange = episodes.Count(e => e.BelowRange),
        };
    }

    /// <summary>
    /// <paramref name="readings"/> ordered by time, as <c>OrderBy(r =&gt; r.Mills)</c> orders them.
    /// Readings arrive from the repositories already in ascending time, and a stable sort of a
    /// series already in order returns it unchanged, so the sort runs only when one is out of order.
    /// </summary>
    private static List<SensorGlucose> InTimeOrder(IEnumerable<SensorGlucose> readings)
    {
        var list = readings.ToList();
        for (var i = 1; i < list.Count; i++)
        {
            if (list[i].Mills < list[i - 1].Mills)
                return list.OrderBy(reading => reading.Mills).ToList();
        }

        return list;
    }

    #endregion

    #region Glucose Distribution

    /// <summary>
    /// Calculate glucose distribution from entries using configurable bins
    /// </summary>
    /// <param name="entries">Collection of glucose entries</param>
    /// <param name="bins">Distribution bins (optional, uses defaults if not provided)</param>
    /// <returns>Collection of distribution data points</returns>
    public IEnumerable<DistributionDataPoint> CalculateGlucoseDistribution(
        IEnumerable<SensorGlucose> entries,
        IEnumerable<DistributionBin>? bins = null
    )
    {
        var glucoseValues = ExtractGlucoseValues(entries);
        return CalculateGlucoseDistributionFromValues(glucoseValues, bins);
    }

    /// <summary>
    /// Calculate glucose distribution from raw glucose values
    /// </summary>
    /// <param name="glucoseValues">Collection of glucose values</param>
    /// <param name="bins">Distribution bins (optional, uses defaults if not provided)</param>
    /// <returns>Collection of distribution data points</returns>
    private IEnumerable<DistributionDataPoint> CalculateGlucoseDistributionFromValues(
        IEnumerable<double> glucoseValues,
        IEnumerable<DistributionBin>? bins = null
    )
    {
        bins ??= DefaultDistributionBins;

        var readings = glucoseValues.Where(IsPlausibleReading).Order().ToList();

        if (!readings.Any())
        {
            return Enumerable.Empty<DistributionDataPoint>();
        }

        // Count readings in each bin
        var counts = bins.Select(bin => new DistributionDataPoint
        {
            Range = bin.Range,
            Count = Math.Max(0,
                SortedSearch.FirstWhere(readings, reading => !(reading <= bin.Max))
                - SortedSearch.FirstWhere(readings, reading => reading >= bin.Min)),
            Percent = 0,
        })
            .ToList();

        // Calculate percentages
        var total = readings.Count;
        foreach (var bin in counts)
        {
            bin.Percent = total > 0 ? ScaledRounding.Round((double)bin.Count / total * 100, 1) : 0;
        }

        // Filter out empty bins
        return counts.Where(bin => bin.Count > 0);
    }

    /// <summary>
    /// Calculate estimated HbA1C as a formatted string
    /// </summary>
    /// <param name="values">Collection of glucose values</param>
    /// <returns>Estimated HbA1C as a formatted string</returns>
    public string CalculateEstimatedHbA1C(IEnumerable<double> values)
    {
        var valuesList = values as IList<double> ?? values.ToList();

        return CalculateEstimatedA1C(CalculateMean(valuesList)).ToString("F1");
    }

    /// <summary>
    /// Distinct local days an hour needs readings on before
    /// <see cref="CalculateHourlyPatterns"/> ranks it. Counted in days rather than readings alone so
    /// that one day of dense data cannot pass as a pattern.
    /// </summary>
    public const int HourlyPatternsMinimumDays = 5;

    /// <summary>
    /// Readings an hour needs in all before <see cref="CalculateHourlyPatterns"/> ranks it: five
    /// days of a fifteen-minute sensor, so a sensor that drops out for most of each day does not
    /// rank on a handful of values.
    /// </summary>
    public const int HourlyPatternsMinimumReadings = 20;

    /// <summary>
    /// Percentage points of time in range the best and worst ranked hours must differ by before
    /// <see cref="CalculateHourlyPatterns"/> names either. Five points is the smallest step the
    /// consensus time-in-range guidance treats as meaningful, about 72 minutes a day; below it the
    /// ordering is noise, and the report would call 70.1% better than 70.0%.
    /// </summary>
    public const double HourlyPatternsMinimumSpread = 5;

    /// <summary>
    /// Distinct local days an hour needs a reading below range on before
    /// <see cref="CalculateHourlyPatterns"/> lists it as most below range, so one low reading, or one
    /// bad day at that hour, does not read as a pattern.
    /// </summary>
    public const int HourlyPatternsMinimumLowDays = 2;

    private const int HourlyPatternsListLength = 3;

    /// <inheritdoc/>
    public IEnumerable<AveragedStats> CalculateAveragedStats(
        IEnumerable<SensorGlucose> entries,
        TimeZoneInfo? tenantTimeZone,
        DiabetesPopulation population = TargetGroups.Default
    )
    {
        var byHour = GroupByLocalHour(entries, tenantTimeZone);
        var bands = HourlyBandScale(ThresholdsOf(population));
        return Enumerable.Range(0, 24).Select(hour => HourStats<AveragedStats>(hour, byHour[hour], bands, out _)).ToList();
    }

    /// <inheritdoc/>
    public HourlyPatterns CalculateHourlyPatterns(
        IEnumerable<SensorGlucose> entries,
        TimeZoneInfo? tenantTimeZone
    )
    {
        var byHour = GroupByLocalHour(entries, tenantTimeZone);
        var hours = new List<HourlyPattern>(24);
        var lowDays = new int[24];

        for (var hour = 0; hour < 24; hour++)
        {
            var pattern = HourStats<HourlyPattern>(hour, byHour[hour], HourlyBands, out var bands);
            var total = bands.Sum();
            var below = bands[(int)HourlyBand.VeryLow] + bands[(int)HourlyBand.Low];
            var above = bands[(int)HourlyBand.High] + bands[(int)HourlyBand.VeryHigh];

            pattern.BelowRange = RoundedPercent(below, total);
            pattern.AboveRange = RoundedPercent(above, total);
            pattern.InRange = RoundedPercent(total - below - above, total);
            pattern.MainExcursion = (below, above) switch
            {
                (0, 0) => HourlyExcursion.None,
                _ when below > above => HourlyExcursion.Below,
                _ when above > below => HourlyExcursion.Above,
                _ => HourlyExcursion.Mixed,
            };
            pattern.IsRanked =
                pattern.DayCount >= HourlyPatternsMinimumDays
                && pattern.Count >= HourlyPatternsMinimumReadings;
            lowDays[hour] = byHour[hour].Readings
                .Where(r => r.Mgdl < Consensus.Low)
                .Select(r => r.Day)
                .Distinct()
                .Count();

            hours.Add(pattern);
        }

        // One order, best first. The hour only fixes where equal hours sit in it; which hours are
        // named never depends on it (see SelectBestAndWorst).
        var ranked = hours
            .Where(h => h.IsRanked)
            .OrderByDescending(h => h.InRange)
            .ThenBy(h => h.BelowRange)
            .ThenBy(h => h.Hour)
            .ToList();

        var (best, worst) = SelectBestAndWorst(ranked);

        var belowCandidates = ranked
            .Where(h => h.BelowRange > 0 && lowDays[h.Hour] >= HourlyPatternsMinimumLowDays)
            .OrderByDescending(h => h.BelowRange)
            .ThenBy(h => h.Hour)
            .ToList();
        var belowCount = Math.Min(HourlyPatternsListLength, belowCandidates.Count);
        while (belowCount > 0
            && belowCount < belowCandidates.Count
            && belowCandidates[belowCount - 1].BelowRange == belowCandidates[belowCount].BelowRange)
            belowCount--;
        var mostBelow = belowCandidates.Take(belowCount).ToList();

        return new HourlyPatterns
        {
            Comparison = hours.All(h => h.Count == 0) ? HourlyComparison.NoReadings
                : ranked.Count < 2 ? HourlyComparison.TooLittleData
                : best.Count == 0 && worst.Count == 0 ? HourlyComparison.CloseTogether
                : HourlyComparison.Ranked,
            Hours = hours,
            OutsideSensorRange = ShareOf(byHour.SelectMany(h => h.Covered)),
            BestHours = best,
            WorstHours = worst,
            MostBelowRangeHours = mostBelow,
            RankedHourCount = ranked.Count,
            MinimumDaysToRank = HourlyPatternsMinimumDays,
            MinimumReadingsToRank = HourlyPatternsMinimumReadings,
            MinimumSpreadToRank = HourlyPatternsMinimumSpread,
            MinimumLowDaysToList = HourlyPatternsMinimumLowDays,
            Thresholds = ThresholdsOf(TargetGroups.Default),
            ClockBasis = tenantTimeZone is null ? HourlyClockBasis.ReadingOffsets : HourlyClockBasis.TenantTimeZone,
            TimeZone = tenantTimeZone?.Id,
        };
    }

    /// <summary>
    /// The best hours from the head of <paramref name="ranked"/> and the worst from its tail, each
    /// at most <see cref="HourlyPatternsListLength"/> and at most half the hours, so the two never
    /// share an hour. From there the lists shrink from their inner ends until three rules hold:
    /// <list type="bullet">
    /// <item>No listed hour ties, on time in range and time below range, the first hour left off
    /// its list; which of two equal hours makes the list would otherwise come down to the clock.</item>
    /// <item>Every best hour beats the worst ranked hour, and every worst hour trails the best,
    /// by at least <see cref="HourlyPatternsMinimumSpread"/>.</item>
    /// <item>Every best hour beats every worst hour by at least the same spread. When they do not,
    /// the longer list gives up its innermost hour, or both do when they are the same length.</item>
    /// </list>
    /// Either list may end up empty while the other is not: one hour well below 23 equal ones is
    /// named worst with no best.
    /// </summary>
    private static (List<HourlyPattern> Best, List<HourlyPattern> Worst) SelectBestAndWorst(
        List<HourlyPattern> ranked
    )
    {
        var count = ranked.Count;
        var bestCount = Math.Min(HourlyPatternsListLength, count / 2);
        var worstCount = bestCount;

        static bool Ties(HourlyPattern a, HourlyPattern b) =>
            a.InRange == b.InRange && a.BelowRange == b.BelowRange;

        HourlyPattern InnermostBest() => ranked[bestCount - 1];
        HourlyPattern InnermostWorst() => ranked[count - worstCount];

        bool changed;
        do
        {
            changed = false;

            if (bestCount > 0 && Ties(InnermostBest(), ranked[bestCount]))
            {
                bestCount--;
                changed = true;
            }
            else if (worstCount > 0 && Ties(InnermostWorst(), ranked[count - worstCount - 1]))
            {
                worstCount--;
                changed = true;
            }
            else if (bestCount > 0 && InnermostBest().InRange - ranked[^1].InRange < HourlyPatternsMinimumSpread)
            {
                bestCount--;
                changed = true;
            }
            else if (worstCount > 0 && ranked[0].InRange - InnermostWorst().InRange < HourlyPatternsMinimumSpread)
            {
                worstCount--;
                changed = true;
            }
            else if (bestCount > 0
                && worstCount > 0
                && InnermostBest().InRange - InnermostWorst().InRange < HourlyPatternsMinimumSpread)
            {
                if (bestCount > worstCount)
                    bestCount--;
                else if (worstCount > bestCount)
                    worstCount--;
                else
                {
                    bestCount--;
                    worstCount--;
                }
                changed = true;
            }
        } while (changed);

        var best = ranked.Take(bestCount).ToList();
        var worst = ranked
            .Skip(count - worstCount)
            .OrderBy(h => h.InRange)
            .ThenByDescending(h => h.BelowRange)
            .ThenBy(h => h.Hour)
            .ToList();

        return (best, worst);
    }

    private readonly record struct LocalReading(SensorGlucose Reading, DateOnly Day)
    {
        public double Mgdl => Reading.Mgdl;
    }

    /// <summary>The minutes an instant's reading stands for, per <see cref="GlucoseCadence.ReadingMinutes"/>.</summary>
    private readonly record struct CoveredReading(SensorGlucose Reading, double Minutes);

    /// <summary>
    /// One local hour: every plausible reading, for the counts and spreads, and the instants among
    /// them with the minutes each covers, for the bands.
    /// </summary>
    private sealed record HourBucket(List<LocalReading> Readings, List<CoveredReading> Covered);

    /// <summary>
    /// Plausible readings grouped by hour of the tenant's local clock. A reading's own
    /// <c>UtcOffset</c> is ignored when <paramref name="tenantTimeZone"/> is given: it records the
    /// uploader's offset, which differs between devices and would split one local hour across
    /// several buckets. Without a timezone it is the only local clock there is, so each reading is
    /// placed by its own offset, and on UTC when it has none.
    /// <para>
    /// The minutes each instant covers are read off the whole series, so a reading's credit is
    /// never cut short by the hour boundary, and it counts toward the hour it was taken in.
    /// </para>
    /// <para>
    /// On the day the clock falls back, the repeated hour receives both of its occurrences and so
    /// carries double weight for that day; on the day it springs forward the skipped hour has no
    /// readings.
    /// </para>
    /// </summary>
    private static HourBucket[] GroupByLocalHour(
        IEnumerable<SensorGlucose> entries,
        TimeZoneInfo? tenantTimeZone
    )
    {
        var byHour = new HourBucket[24];
        for (var hour = 0; hour < 24; hour++)
            byHour[hour] = new HourBucket([], []);

        DateTimeOffset LocalTime(SensorGlucose entry)
        {
            var instant = DateTimeOffset.FromUnixTimeMilliseconds(entry.Mills);
            return tenantTimeZone is not null
                ? TimeZoneInfo.ConvertTime(instant, tenantTimeZone)
                : instant.ToOffset(TimeSpan.FromMinutes(entry.UtcOffset is { } minutes && Math.Abs(minutes) <= MaxUtcOffsetMinutes ? minutes : 0));
        }

        var plausible = InTimeOrder(entries.Where(entry => entry.Mills > 0 && IsPlausibleReading(entry)));
        foreach (var entry in plausible)
        {
            var local = LocalTime(entry);
            byHour[local.Hour].Readings.Add(new LocalReading(entry, DateOnly.FromDateTime(local.DateTime)));
        }

        var instants = GlucoseCadence.Instants(plausible, Consensus);
        var (instantMinutes, _) = GlucoseCadence.ReadingMinutes(instants);
        for (var i = 0; i < instants.Count; i++)
            byHour[LocalTime(instants[i]).Hour].Covered.Add(new CoveredReading(instants[i], instantMinutes[i]));

        return byHour;
    }

    private T HourStats<T>(int hour, HourBucket bucket, GlucoseZoneScale scale, out double[] bandMinutes)
        where T : AveragedStats, new()
    {
        var readings = bucket.Readings;
        var basicStats = CalculateBasicStats([.. readings.Select(r => r.Reading)]);

        var minutesByBand = new double[scale.ZoneCount];
        foreach (var covered in bucket.Covered)
            minutesByBand[scale.Classify(covered.Reading.Mgdl)] += covered.Minutes;
        bandMinutes = minutesByBand;
        var coveredMinutes = minutesByBand.Sum();

        double Percent(HourlyBand band) => RoundedPercent(minutesByBand[(int)band], coveredMinutes);

        return new T
        {
            Hour = hour,
            Count = basicStats.Count,
            DayCount = readings.Select(r => r.Day).Distinct().Count(),
            Mean = basicStats.Mean,
            Median = basicStats.Median,
            Min = basicStats.Min,
            Max = basicStats.Max,
            MinOutsideSensorRange = basicStats.MinOutsideSensorRange,
            MaxOutsideSensorRange = basicStats.MaxOutsideSensorRange,
            OutsideSensorRange = ShareOf(bucket.Covered),
            StandardDeviation = basicStats.StandardDeviation,
            Percentiles = basicStats.Percentiles,
            TimeInRange = new ExtendedTimeInRangePercentages
            {
                VeryLow = Percent(HourlyBand.VeryLow),
                Low = Percent(HourlyBand.Low),
                TightTarget = Percent(HourlyBand.TightTarget),
                AboveTightTarget = Percent(HourlyBand.AboveTightTarget),
                High = Percent(HourlyBand.High),
                VeryHigh = Percent(HourlyBand.VeryHigh),
            },
        };
    }

    private static SensorRangeShare? ShareOf(IEnumerable<CoveredReading> covered)
    {
        double below = 0, above = 0, whole = 0;
        foreach (var (reading, minutes) in covered)
        {
            whole += minutes;
            if (reading.OutsideSensorRange is SensorRangeSide.Below)
                below += minutes;
            else if (reading.OutsideSensorRange is SensorRangeSide.Above)
                above += minutes;
        }
        return SensorRangeShare.Of(below, above, whole);
    }

    private static double RoundedPercent(double minutes, double coveredMinutes) =>
        ScaledRounding.Round(GlucoseCadence.PercentOfCovered(minutes, coveredMinutes), 1);

    /// <inheritdoc/>
    public IEnumerable<WeekdayGlucoseSlot> CalculateWeekdayAverages(
        IEnumerable<SensorGlucose> entries,
        TimeZoneInfo tenantTimeZone
    )
    {
        const int slotMinutes = 5;

        // slot start -> weekday -> running sum and count, summed once and divided once so every
        // reading in a cell carries the same weight.
        var slots = new SortedDictionary<int, Dictionary<DayOfWeek, (double Sum, int Count)>>();
        foreach (var entry in entries)
        {
            if (entry.Mills <= 0 || entry.Mgdl <= 0)
                continue;

            var local = TimeZoneInfo.ConvertTime(
                DateTimeOffset.FromUnixTimeMilliseconds(entry.Mills),
                tenantTimeZone
            );
            var slot = (local.Hour * 60 + local.Minute) / slotMinutes * slotMinutes;

            if (!slots.TryGetValue(slot, out var byWeekday))
                slots[slot] = byWeekday = new Dictionary<DayOfWeek, (double, int)>();

            var running = byWeekday.GetValueOrDefault(local.DayOfWeek);
            byWeekday[local.DayOfWeek] = (running.Sum + entry.Mgdl, running.Count + 1);
        }

        return slots
            .Select(slot => new WeekdayGlucoseSlot
            {
                MinuteOfDay = slot.Key,
                Mean = slot.Value.ToDictionary(w => w.Key, w => w.Value.Sum / w.Value.Count),
            })
            .ToList();
    }

    #endregion

    #region Treatment Statistics

    /// <summary>
    /// Calculate treatment summary from v4 bolus and carb intake collections
    /// </summary>
    /// <param name="boluses">Collection of boluses</param>
    /// <param name="carbIntakes">Collection of carb intakes</param>
    /// <param name="foodsByCarbIntake">Optional lookup of treatment foods grouped by carb intake ID</param>
    /// <param name="dayCount">Calendar days the collections cover, for the per-day averages</param>
    /// <param name="deliveredTempBasals">The extended boluses given as temp basals, which pair with a meal as <see cref="InsulinDeliveryStatistics.IcRatio"/> does.</param>
    /// <returns>Treatment summary with totals and counts</returns>
    public TreatmentSummary CalculateTreatmentSummary(
        IEnumerable<Bolus> boluses,
        IEnumerable<CarbIntake> carbIntakes,
        IReadOnlyDictionary<Guid, List<TreatmentFood>>? foodsByCarbIntake = null,
        int dayCount = 1,
        DeliveredTempBasals? deliveredTempBasals = null
    )
    {
        var bolusList = boluses.ToList();
        var carbIntakeList = carbIntakes.ToList();

        var summary = new TreatmentSummary
        {
            Totals = new TreatmentTotals { Food = new FoodTotals(), Insulin = new InsulinTotals() },
            TreatmentCount = 0,
        };

        foreach (var bolus in bolusList)
        {
            summary.TreatmentCount++;
            summary.Totals.Insulin.Bolus += bolus.Insulin;
        }

        // Aggregate macronutrients from carb intakes
        foreach (var carbIntake in carbIntakeList)
        {
            summary.TreatmentCount++;

            summary.Totals.Food.Carbs += carbIntake.Carbs;

            // Aggregate fat/protein from food breakdown (TreatmentFood → Food)
            if (foodsByCarbIntake?.TryGetValue(carbIntake.Id, out var foods) == true)
            {
                foreach (var food in foods.Where(f => f.Portions > 0))
                {
                    if (food.FatPerPortion.HasValue)
                        summary.Totals.Food.Fat += (double)(food.FatPerPortion.Value * food.Portions);
                    if (food.ProteinPerPortion.HasValue)
                        summary.Totals.Food.Protein += (double)(food.ProteinPerPortion.Value * food.Portions);
                }
            }
        }

        summary.BolusCount = bolusList.Count;
        summary.CarbEntryCount = carbIntakeList.Count;
        summary.AveragePerBolus =
            summary.BolusCount > 0 ? summary.Totals.Insulin.Bolus / summary.BolusCount : 0;
        summary.AverageCarbsPerEntry =
            summary.CarbEntryCount > 0 ? summary.Totals.Food.Carbs / summary.CarbEntryCount : 0;

        var days = dayCount > 0 ? dayCount : 1;
        summary.DailyBoluses = (double)summary.BolusCount / days;
        summary.DailyCarbs = summary.Totals.Food.Carbs / days;

        summary.CarbToInsulinRatio = PairMealBoluses(bolusList, ExtendedBolusDoses(deliveredTempBasals), carbIntakeList).Ratio;

        return summary;
    }

    /// <summary>
    /// Calculate overall averages across multiple days
    /// </summary>
    /// <param name="dailyDataPoints">Collection of daily data points</param>
    /// <returns>Overall averages or null if no data</returns>
    public OverallAverages? CalculateOverallAverages(IEnumerable<DayData> dailyDataPoints)
    {
        var dataPoints = dailyDataPoints.ToList();
        if (!dataPoints.Any())
            return null;

        var totals = dataPoints.Aggregate(
            new
            {
                BolusInsulin = 0.0,
                TotalCarbs = 0.0,
                TotalProtein = 0.0,
                TotalFat = 0.0,
                TimeInRange = 0.0,
                TightTimeInRange = 0.0,
                DaysWithData = 0,
            },
            (acc, day) =>
            {
                var bolusInsulin = day.TreatmentSummary.Totals.Insulin.Bolus;

                return new
                {
                    BolusInsulin = acc.BolusInsulin + bolusInsulin,
                    TotalCarbs = acc.TotalCarbs + day.TreatmentSummary.Totals.Food.Carbs,
                    TotalProtein = acc.TotalProtein + day.TreatmentSummary.Totals.Food.Protein,
                    TotalFat = acc.TotalFat + day.TreatmentSummary.Totals.Food.Fat,
                    TimeInRange = acc.TimeInRange + day.TimeInRanges.Percentages.Target,
                    TightTimeInRange = acc.TightTimeInRange
                        + day.TimeInRanges.Percentages.TightTarget,
                    DaysWithData = acc.DaysWithData + (bolusInsulin > 0 ? 1 : 0),
                };
            }
        );

        var daysCount = Math.Max(totals.DaysWithData, 1);

        return new OverallAverages
        {
            AvgBolus = totals.BolusInsulin / daysCount,
            AvgCarbs = totals.TotalCarbs / daysCount,
            AvgProtein = totals.TotalProtein / daysCount,
            AvgFat = totals.TotalFat / daysCount,
            AvgTimeInRange = totals.TimeInRange / dataPoints.Count,
            AvgTightTimeInRange = totals.TightTimeInRange / dataPoints.Count,
        };
    }

    /// <summary>
    /// Internal building block: calculates bolus-only stats.
    /// Called by the public overload which adds basal data on top. <paramref name="extendedBolusInsulin"/>
    /// is the bolus insulin extended boluses gave as temp basals: manual bolus insulin, but no bolus
    /// event. <paramref name="extendedDoses"/> are those that pair a meal.
    /// </summary>
    private InsulinDeliveryStatistics CalculateBolusDeliveryStatistics(
        IEnumerable<Bolus> boluses,
        IEnumerable<Bolus> algorithmBoluses,
        IEnumerable<CarbIntake> carbIntakes,
        DateTime startDate,
        DateTime endDate,
        double extendedBolusInsulin,
        IReadOnlyList<InsulinDose> extendedDoses
    )
    {
        var manualList = CountedBoluses(boluses).ToList();
        var automaticList = CountedBoluses(algorithmBoluses).ToList();
        var carbList = carbIntakes.ToList();

        var dayCount = WindowDays(startDate, endDate);

        var pairing = PairMealBoluses([.. manualList, .. automaticList], extendedDoses, carbList);

        double manualBolus = 0;
        int correctionBoluses = 0;
        int mealBoluses = 0;

        for (var i = 0; i < manualList.Count; i++)
        {
            var bolus = manualList[i];
            manualBolus += bolus.Insulin;

            if (pairing.Paired[i])
                mealBoluses++;
            else if (!bolus.Automatic)
                correctionBoluses++;
        }

        var automaticBolus = automaticList.Sum(b => b.Insulin);
        var totalBolus = manualBolus + automaticBolus + extendedBolusInsulin;

        double totalCarbs = carbList.Sum(c => c.Carbs);
        int carbCount = carbList.Count;

        var manualCount = manualList.Count;
        var bolusesPerDay = (double)manualCount / dayCount;

        return new InsulinDeliveryStatistics
        {
            TotalBolus = ScaledRounding.Round(totalBolus, 2),
            ManualBolus = ScaledRounding.Round(manualBolus + extendedBolusInsulin, 2),
            AutomaticBolus = ScaledRounding.Round(automaticBolus, 2),
            TotalBasal = 0,
            TotalInsulin = ScaledRounding.Round(totalBolus, 2),
            TotalCarbs = ScaledRounding.Round(totalCarbs, 1),
            CarbsPerDay = ScaledRounding.Round(totalCarbs / dayCount, 1),
            ManualBolusCount = manualCount,
            AutomaticBolusCount = automaticList.Count,
            BasalCount = 0,
            InsulinEventCount = manualCount + automaticList.Count,
            BasalPercent = 0,
            BolusPercent = totalBolus > 0 ? 100 : 0,
            Tdd = ScaledRounding.Round(totalBolus / dayCount, 1),
            ManualBolusPerDay = ScaledRounding.Round((manualBolus + extendedBolusInsulin) / dayCount, 2),
            TotalBolusPerDay = ScaledRounding.Round(totalBolus / dayCount, 2),
            AutomaticBolusPerDay = ScaledRounding.Round(automaticBolus / dayCount, 2),
            AvgBolus = manualCount > 0 ? ScaledRounding.Round(manualBolus / manualCount, 2) : 0,
            MealBoluses = mealBoluses,
            CorrectionBoluses = correctionBoluses,
            MealBolusesPerDay = ScaledRounding.Round((double)mealBoluses / dayCount, 1),
            CorrectionBolusesPerDay = ScaledRounding.Round((double)correctionBoluses / dayCount, 1),
            MealBolusPercent = manualCount > 0 ? ScaledRounding.Round(mealBoluses * 100.0 / manualCount, 1) : 0,
            CorrectionBolusPercent =
                manualCount > 0 ? ScaledRounding.Round(correctionBoluses * 100.0 / manualCount, 1) : 0,
            IcRatio = pairing.Ratio,
            UnpairedCarbs = ScaledRounding.Round(pairing.UnpairedCarbs, 1),
            BolusesPerDay = ScaledRounding.Round(bolusesPerDay, 1),
            WindowDays = dayCount,
            StartDate = startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            EndDate = endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            CarbCount = carbCount,
            CarbBolusCount = mealBoluses,
        };
    }

    /// <summary>
    /// The insulin-to-carb ratio as dosed: grams of the meals <see cref="MealPairing"/> pairs a manual
    /// bolus with, over the units of every bolus paired with those meals, to one decimal, or null with
    /// none. An automatic bolus never pairs a meal on its own: the loop gives one before most carb
    /// entries, hypo treatments included. Grams of the other meals are
    /// <see cref="MealBolusPairing.UnpairedCarbs"/>. <paramref name="extendedDoses"/> are the bolus
    /// insulin of extended boluses given as temp basals, each at the start of its record: manual
    /// doses that pair a meal and give it units, though they are not in <see cref="MealBolusPairing.Paired"/>.
    /// </summary>
    private static MealBolusPairing PairMealBoluses(
        IReadOnlyList<Bolus> boluses, IReadOnlyList<InsulinDose> extendedDoses, IReadOnlyList<CarbIntake> carbIntakes)
    {
        var pairing = new MealPairing(carbIntakes.Select(c => new CarbEvent(c.Mills, c.Carbs, c.CorrelationId)));
        var mealOf = new int?[boluses.Count];
        var bolusedMeal = new bool[pairing.Meals.Count];
        for (var i = 0; i < boluses.Count; i++)
        {
            var bolus = boluses[i];
            mealOf[i] = pairing.MealOf(new InsulinDose(bolus.Mills, bolus.Insulin, bolus.Automatic, bolus.CorrelationId));
            if (mealOf[i] is { } meal && !bolus.Automatic && bolus.Insulin > 0)
                bolusedMeal[meal] = true;
        }

        var extendedMeal = new int?[extendedDoses.Count];
        for (var i = 0; i < extendedDoses.Count; i++)
        {
            extendedMeal[i] = pairing.MealOf(extendedDoses[i]);
            if (extendedMeal[i] is { } meal)
                bolusedMeal[meal] = true;
        }

        var mealInsulin = new double[pairing.Meals.Count];
        var paired = new bool[boluses.Count];
        for (var i = 0; i < boluses.Count; i++)
        {
            if (mealOf[i] is not { } meal || !bolusedMeal[meal])
                continue;
            mealInsulin[meal] += boluses[i].Insulin;
            paired[i] = true;
        }

        for (var i = 0; i < extendedDoses.Count; i++)
        {
            if (extendedMeal[i] is { } meal)
                mealInsulin[meal] += extendedDoses[i].Units;
        }

        double pairedGrams = 0, unpairedGrams = 0;
        for (var m = 0; m < pairing.Meals.Count; m++)
        {
            if (mealInsulin[m] > 0)
                pairedGrams += pairing.Meals[m].Grams!.Value;
            else
                unpairedGrams += pairing.Meals[m].Grams!.Value;
        }

        var units = mealInsulin.Sum();
        double? ratio = units > 0 ? ScaledRounding.Round(pairedGrams / units, 1) : null;
        return new MealBolusPairing(ratio, unpairedGrams, paired);
    }

    /// <param name="Paired">Per bolus, in the order given, whether it pairs with a meal.</param>
    /// <param name="Ratio">Grams of paired carbs per unit of meal insulin, rounded to one place; null when no meal has insulin.</param>
    /// <param name="UnpairedCarbs">Grams of the meals no bolus pairs with.</param>
    private readonly record struct MealBolusPairing(double? Ratio, double UnpairedCarbs, bool[] Paired);

    /// <summary>
    /// The bolus insulin of each extended bolus piece in <paramref name="delivered"/> that pairs a meal, at
    /// the start of its record. A record that began before the window is left out: its meal is not in it.
    /// </summary>
    private static List<InsulinDose> ExtendedBolusDoses(DeliveredTempBasals? delivered)
    {
        var doses = new List<InsulinDose>();
        foreach (var piece in delivered?.Pieces ?? [])
        {
            var bolus = DeliveredPieceSplit.Of(piece).Bolus;
            if (bolus > 0 && piece.RecordStartMills >= delivered!.WindowStartMills)
                doses.Add(new InsulinDose(piece.RecordStartMills, bolus, Automatic: false, piece.CorrelationId));
        }

        return doses;
    }

    /// <summary>
    /// The boluses that <see cref="InsulinDeliveryStatistics.TotalBolus"/> and the bolus counts
    /// count: those that delivered insulin.
    /// </summary>
    public static IEnumerable<Bolus> CountedBoluses(IEnumerable<Bolus> boluses) =>
        boluses.Where(b => b.Insulin > 0);

    /// <summary>
    /// Whole days in the requested window, rounded to nearest and at least one: the
    /// <c>WindowDays</c> every insulin response reports and the denominator of every per-day
    /// average over the window. Nearest rather than ceiling, so an end bound written as
    /// 23:59:59.999 or as the next midnight gives one count, and a rolling window whose start was
    /// taken a few milliseconds before its end does not gain a day.
    /// </summary>
    public static int WindowDays(DateTime startDate, DateTime endDate) =>
        Math.Max(1, (int)Math.Round((endDate - startDate).TotalDays));

    /// <summary>
    /// The days the window touches in <paramref name="timeZone"/>, or UTC days without one, at least
    /// one. These are the days <see cref="DataSufficiencyAssessment.DaysWithData"/> counts readings
    /// on, so the total and the count always share a calendar. An end bound on a midnight belongs
    /// to the day before it.
    /// </summary>
    public static int WindowDays(DateTime startDate, DateTime endDate, TimeZoneInfo? timeZone)
    {
        var last = endDate.AddMilliseconds(-1);
        var days = timeZone is null
            ? LocalSlotBinning.UtcDays(startDate, last)
            : LocalSlotBinning.LocalDays(startDate, last, timeZone);
        return Math.Max(1, days.Count);
    }

    /// <summary>
    /// The <see cref="TempBasal.Device"/> of every piece of schedule a reader adds for the time no delivery covers.
    /// PostgreSQL text cannot hold a NUL, so no stored record carries it, and <see cref="ClipOverlappingTempBasals"/>
    /// never ranks the fill into a real stream. The pieces count as insulin but are not delivery records.
    /// </summary>
    public const string ScheduledBasalFillDevice = "\0scheduled-basal-fill";

    private static string MillsToLocalDateString(long mills, TimeZoneInfo tz)
    {
        var utc = DateTimeOffset.FromUnixTimeMilliseconds(mills);
        var local = TimeZoneInfo.ConvertTime(utc, tz);
        return local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>What tells the stream of one temp basal record from another's; see <see cref="ClipOverlappingTempBasals"/>.</summary>
    internal static string TempBasalStreamKey(TempBasal temp) => temp.DeviceId?.ToString() ?? temp.Device ?? string.Empty;

    /// <summary>
    /// How far after an open temp basal another stream may stamp its copy of that same temp: two
    /// loop cycles. See <see cref="ClipOverlappingTempBasals"/>.
    /// </summary>
    internal static readonly TimeSpan MirrorSkewTolerance = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Where to start reading temp basals for a window starting at <paramref name="windowStart"/>:
    /// <see cref="TempBasal.MaxDuration"/> before it, so an open temp, or a pump-set one (no pump
    /// accepts longer), still running at the window's start is in the input. A closed segment longer
    /// than that which starts before this point is not read. A start-ordered read from here is a
    /// range scan on the start index.
    /// </summary>
    public static DateTime TempBasalReadStart(DateTime windowStart) =>
        windowStart <= DateTime.MinValue + TempBasal.MaxDuration
            ? DateTime.MinValue
            : windowStart - TempBasal.MaxDuration;

    /// <summary>
    /// The <see cref="PumpSuspensions"/> of a window starting at <paramref name="windowStart"/>, read over
    /// the time its temp basals are read over (<see cref="TempBasalReadStart"/> to <paramref name="to"/>) as
    /// <see cref="IStateSpanRepository.GetByCategories"/> reads them, so a suspension still open when the
    /// read starts is among them. Each one still open or expired is <see cref="PumpSuspensions.ResumedBy"/> the
    /// deliveries in its <see cref="PumpSuspensions.ResumeWindows"/> window, read over that window
    /// whatever window the caller asked for. A suspension whose window ends at or before the temp basal
    /// read start stays at its cap or end, which is before anything the caller reads, and reads no deliveries. The pump
    /// statuses are read only around the deliveries found.
    /// </summary>
    /// <remarks>
    /// The temp basal read takes the whole window: the repository cannot filter by rate, and any number
    /// of zero-rate or suspended records may precede the first delivery, so no smaller limit finds it
    /// correctly. A caller under the 24 hour history clamp does not see deliveries older than the
    /// clamp, so a suspension that old ends at its cap for that caller.
    /// </remarks>
    public static async Task<PumpSuspensions> ReadPumpSuspensionsAsync(
        IStateSpanRepository stateSpans,
        ITempBasalRepository tempBasals,
        IBolusRepository boluses,
        IPumpSnapshotRepository pumpSnapshots,
        DateTime windowStart,
        DateTime to,
        CancellationToken ct)
    {
        var suspensions = PumpSuspensions.Of(
            (await stateSpans.GetByCategories([StateSpanCategory.PumpMode], TempBasalReadStart(windowStart), to, ct))
            .GetValueOrDefault(StateSpanCategory.PumpMode) ?? []);
        var readStartMills = TempBasalReadStart(windowStart).ToMills();
        var reads = await Task.WhenAll(suspensions.ResumeWindows.Where(w => w.Before > readStartMills).Select(async w =>
        {
            var (from, until) = ((w.After + 1).ToUtcDateTime(), w.Before.ToUtcDateTime());
            var temps = tempBasals.GetAsync(
                from: from, to: until, device: null, source: null, limit: int.MaxValue, offset: 0, descending: false, ct: ct);
            var given = boluses.GetAsync(
                from: from, to: until, device: null, source: null, limit: int.MaxValue, offset: 0, descending: false, ct: ct);
            var (read, bolused) = ((await temps).ToList(), (await given).ToList());
            var deliveries = PumpSuspensions.DeliveriesIn(read, bolused).ToList();
            var statuses = deliveries.Count == 0
                ? []
                : await pumpSnapshots.GetAsync(
                    from: deliveries[0].ToUtcDateTime() - PumpSuspensions.Confirmed,
                    to: deliveries[^1].ToUtcDateTime() + PumpSuspensions.Confirmed,
                    device: null, source: null, limit: int.MaxValue, offset: 0, descending: false, ct: ct);
            return (Temps: read, Boluses: bolused, Statuses: statuses);
        }));
        return suspensions.ResumedBy(
            reads.SelectMany(r => r.Temps), reads.SelectMany(r => r.Boluses),
            reads.SelectMany(r => r.Statuses).DistinctBy(s => s.Id));
    }

    /// <summary>
    /// The longest a basal injection's piece runs (<see cref="BasalInjectionPieces"/>): a DIA
    /// recorded longer than this is taken as this.
    /// </summary>
    public static readonly TimeSpan MaxBasalInjectionDuration = TimeSpan.FromHours(72);

    /// <summary>
    /// Where to read basal injections for <see cref="BasalInjectionPieces"/> over a window: from
    /// <see cref="MaxBasalInjectionDuration"/> before it, so a dose still running at its start is in
    /// the input, to as long after it, so the last dose in it ends at the next one. Only for rates: a
    /// total of units injected in a window counts the doses given in it.
    /// </summary>
    public static (DateTime From, DateTime To) BasalInjectionReadSpan(DateTime windowStart, DateTime windowEnd) =>
        (
            windowStart <= DateTime.MinValue + MaxBasalInjectionDuration
                ? DateTime.MinValue
                : windowStart - MaxBasalInjectionDuration,
            windowEnd >= DateTime.MaxValue - MaxBasalInjectionDuration
                ? DateTime.MaxValue
                : windowEnd + MaxBasalInjectionDuration
        );

    /// <summary>
    /// Basal injections as constant-rate <see cref="TempBasalOrigin.Scheduled"/> pieces, in start
    /// order, so a steady daily dose reads as a flat rate and a missed dose as a gap. The rate is the
    /// dosing, not the insulin's action.
    /// </summary>
    /// <remarks>
    /// A dose runs until the next dose, and no longer than its insulin's DIA, or 24 hours when it has
    /// none, or <see cref="MaxBasalInjectionDuration"/>. Doses given at the same instant are one dose
    /// of their summed units, lasting the longest of their caps. Doses of no units are skipped.
    /// The pieces are not cut to a window: <see cref="BasalInjectionsDeliveredWithin"/> does that.
    /// </remarks>
    public static List<TempBasal> BasalInjectionPieces(IEnumerable<BasalInjection> basalInjections)
    {
        var doses = basalInjections
            .Where(bi => bi.Units > 0)
            .GroupBy(bi => bi.Mills)
            .OrderBy(g => g.Key)
            .Select(g => (
                Mills: g.Key,
                Units: g.Sum(bi => bi.Units),
                CapMs: g.Max(bi => (long)(BasalInjectionCap(bi).TotalMilliseconds))))
            .ToList();

        var pieces = new List<TempBasal>(doses.Count);
        for (var i = 0; i < doses.Count; i++)
        {
            var (start, units, capMs) = doses[i];
            var end = start + capMs;
            if (i + 1 < doses.Count)
                end = Math.Min(end, doses[i + 1].Mills);
            pieces.Add(new TempBasal
            {
                StartTimestamp = start.ToUtcDateTime(),
                EndTimestamp = end.ToUtcDateTime(),
                Rate = units / ((double)(end - start) / LocalSlotBinning.HourMs),
                Origin = TempBasalOrigin.Scheduled,
            });
        }

        return pieces;
    }

    /// <summary>
    /// The part of each of <see cref="BasalInjectionPieces"/> that lies inside the window from
    /// <paramref name="startDate"/> to <paramref name="untilMills"/>.
    /// </summary>
    /// <remarks>
    /// Not through <see cref="ClipOverlappingTempBasals"/>: an injection is not a pump stream, so it
    /// neither replaces a temp basal running beside it nor is replaced by one. The pieces never
    /// overlap each other.
    /// </remarks>
    public static List<TempBasal> BasalInjectionsDeliveredWithin(
        IEnumerable<BasalInjection> basalInjections, DateTime startDate, long untilMills)
    {
        var startMills = startDate.ToMills();
        var result = new List<TempBasal>();
        foreach (var piece in BasalInjectionPieces(basalInjections))
        {
            var start = Math.Max(piece.StartMills, startMills);
            var end = Math.Min(piece.EndMills!.Value, untilMills);
            if (end > start)
                result.Add(start == piece.StartMills && end == piece.EndMills ? piece : piece.WithSpan(start, end));
        }

        return result;
    }

    private static TimeSpan BasalInjectionCap(BasalInjection bi) =>
        bi.InsulinContext?.Dia is double dia and > 0
            ? TimeSpan.FromHours(Math.Min(dia, MaxBasalInjectionDuration.TotalHours))
            : TimeSpan.FromHours(24);

    /// <summary>
    /// Temp basals as delivered: each piece of a record during which it set the pump's rate, as a
    /// copy with the piece's start and end, in start order. Every reader of basal delivery reads
    /// temp basals through this.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A stream is the records of one <c>DeviceId</c>, else one <c>Device</c>. Within a stream a
    /// record ends where the next starts: loop systems write a new temp every few minutes with a
    /// 30 to 120 minute declared duration, and each cancels the one before on the pump. A record
    /// whose end is its start is a cancel: it ends the record before it and delivers nothing, and a
    /// cancel at the instant a new temp starts ends the one before, not the new one. A record with
    /// no end is still running, so it runs to the earliest of: the next record of its stream; the
    /// first later start of a successor stream or of a stream that outranks it; the first record of
    /// any other stream that starts more than <see cref="MirrorSkewTolerance"/> after it; its start
    /// plus <see cref="TempBasal.MaxDuration"/>; and <paramref name="untilMills"/>. A successor is a
    /// stream whose first record starts after it:
    /// a stream that stops, as at a pump switch, cannot claim the time the stream that took over
    /// recorded after it. A stream that outranks it describes the pump wherever it has records, so a
    /// mirror's copy cannot run past the loop's own records. A lower-ranked stream with a record at
    /// or before it ran beside it, as a mirror does, and a mirror's copy of the same running temp
    /// lands within the tolerance, so that copy cannot cut the temp short. A record of that stream
    /// past the tolerance shows the stream records on after this one went quiet, so it ends it. No
    /// pump accepts a temp longer than <see cref="TempBasal.MaxDuration"/>, so no record with no end
    /// delivers past it, even where its own stream's next record comes days later after an upload
    /// gap. A mirror whose earlier records are not in the input reads
    /// as a successor, so a reader fetches with lookback before the window.
    /// </para>
    /// <para>
    /// Where a stream's start would end it, that stream can hold a copy of the same temp with no known rate. The copy
    /// does not say that the rate changed, but its end, or the next record of its stream, says when the temp stopped.
    /// A copy starts within the tolerance after the temp. It can start with it or that much before it too, where it
    /// still runs then and neither stream has a record that fits better. A stream has one copy of a temp, so a record
    /// after the copy is another temp.
    /// </para>
    /// <para>
    /// A record with no known rate (<see cref="TempBasalOriginExtensions.DeliveredRate"/>) does not say how much was
    /// delivered, so it keeps only the time that no record of a known rate covers, whatever their ranks. It still ends
    /// the record before it in its stream, and a record with no end as any other start does. One with no end does not
    /// say how long either, so it also ends where the pump next suspends or resumes, and leaves a suspension its time.
    /// One with an end leaves its time to a suspension that starts after it. One that starts during a suspension stays
    /// unknown there, since the pump may have resumed, also in a suspension that overlaps that one, which can be another
    /// source's record of it. One that starts where that one ends was reported after the temp, so it counts.
    /// </para>
    /// <para>
    /// A patient wears one pump, so where streams overlap only one of them describes its delivery.
    /// Another source can mirror the loop's temps, such as Tidepool history beside Trio's own, and
    /// summing both counts the same insulin twice. The stream holding a temp its own device's APS
    /// snapshots judged (<see cref="TempBasalOriginEvidence.Snapshot"/>, or an
    /// <see cref="TempBasal.ApsSnapshotId"/> with that evidence or none) is the loop's own and wins. A
    /// snapshot judges a temp only some time after it is stored, and never one whose upload stated
    /// its origin, so next comes a stream a closed-loop uploader wrote
    /// (<see cref="TempBasalOriginProvenance.IsAidUploader"/>), which wins in every window that holds
    /// one of its records, and then a stream with no temp judged only by another device's snapshots
    /// (<see cref="TempBasalOriginEvidence.OtherDevice"/>): such a temp is most often a
    /// mirror's copy of the loop's, and the loop's own stream, stating its origin, has no judgement to
    /// show. Among the rest the stream with more records wins, since it steps the rate more finely;
    /// then the one whose first record is earlier, then the lower stream key, so the result never
    /// depends on read order. A losing record keeps
    /// only the time no winning stream covers, so a mirror still counts where the loop's own records
    /// are missing.
    /// </para>
    /// <para>
    /// A suspended pump delivers nothing, so the time of <paramref name="suspensions"/> that no such piece
    /// covers is a zero-rate <see cref="TempBasalOrigin.Suspended"/> piece of the suspension's own.
    /// A temp basal of a known rate recorded over part of a suspension keeps that part, and a source that writes a
    /// suspended temp as well as the suspension counts it once.
    /// </para>
    /// <para>
    /// An extended bolus the pump gives beside its basal (<see cref="TempBasal.ExtendedBolusRate"/>) is no record of a
    /// stream: it is laid over the pieces of the others (<see cref="ExtendedBolusOverlay"/>).
    /// </para>
    /// <para>
    /// The pieces are records again, so clipping them again changes nothing.
    /// </para>
    /// </remarks>
    /// <param name="tempBasals">The temp basal records, in any order.</param>
    /// <param name="suspensions">Read as no delivery wherever no temp basal of a known rate covers them, except as the remarks say.</param>
    /// <param name="untilMills">
    /// Where a record with no end stops: now, or the end of the window read when that ends first. A
    /// suspension with no end stops as <see cref="PumpSuspensions.Until"/> says.
    /// </param>
    public static List<TempBasal> ClipOverlappingTempBasals(
        IEnumerable<TempBasal> tempBasals, PumpSuspensions suspensions, long untilMills)
    {
        var records = tempBasals as IReadOnlyCollection<TempBasal> ?? [.. tempBasals];
        var beside = records.Where(tb => tb.ExtendedBolusRate is not null).ToList();
        if (beside.Count > 0)
            return ExtendedBolusOverlay.Over(
                ClipOverlappingTempBasals(records.Where(tb => tb.ExtendedBolusRate is null).ToList(), suspensions, untilMills),
                beside, untilMills);

        var result = new List<TempBasal>();
        var covered = new GrowingIntervals();
        var ranked = RankedTemps(records, suspensions, untilMills).ToList();
        var stops = suspensions.Until(untilMills).ToList();
        var stretches = OverlappingAsOne(stops);
        CoverByStream(ranked.Where(t => t.Kind == TempKind.Known), Keep);
        CoverByStream(ranked.Where(t => t.Kind == TempKind.EndedUnknown), KeepOutsideLaterSuspensions);

        foreach (var suspension in stops)
        {
            var (start, end) = (suspension.StartMills, suspension.EndMills!.Value);
            covered.ForEachGap(start, end, (from, to) => result.Add(suspension.WithSpan(from, to)));
            covered.Add(start, end);
        }

        foreach (var (temp, end, _, _) in ranked.Where(t => t.Kind == TempKind.OpenUnknown))
        {
            covered.ForEachGap(temp.StartMills, end, (from, to) => result.Add(temp.WithSpan(from, to)));
            covered.Add(temp.StartMills, end);
        }

        return [.. result.OrderBy(tb => tb.StartMills)];

        // The records of one stream do not hide each other, so they cover only the streams after it.
        void CoverByStream(IEnumerable<RankedTemp> temps, Action<TempBasal, long, long, List<MillsInterval>> keep)
        {
            var own = new List<MillsInterval>();
            var rank = 0;
            foreach (var (temp, end, tempRank, _) in temps)
            {
                if (tempRank != rank)
                    CoverOwn();
                rank = tempRank;
                covered.ForEachGap(temp.StartMills, end, (from, to) => keep(temp, from, to, own));
            }
            CoverOwn();

            void CoverOwn()
            {
                covered.Add(own);
                own.Clear();
            }
        }

        void Keep(TempBasal temp, long from, long to, List<MillsInterval> own)
        {
            if (to <= from)
                return;
            result.Add(temp.WithSpan(from, to));
            own.Add(new MillsInterval(from, to));
        }

        void KeepOutsideLaterSuspensions(TempBasal temp, long gapStart, long gapEnd, List<MillsInterval> own)
        {
            var from = gapStart;
            for (var i = SortedSearch.FirstEndingAfter(stretches, gapStart, static s => s.End);
                i < stretches.Count && stretches[i].Start < gapEnd;
                i++)
            {
                if (stretches[i].Start <= temp.StartMills)
                    continue;
                Keep(temp, from, stretches[i].Start, own);
                from = stretches[i].End;
            }
            Keep(temp, from, gapEnd, own);
        }
    }

    /// <summary>
    /// The records to end at <paramref name="atMills"/> so that none delivers then: the one whose piece
    /// (<see cref="ClipOverlappingTempBasals"/>) covers it, then the one that would take over once that is ended,
    /// and so on. While a suspension covers the instant, the ones that have an end and no known rate count too,
    /// because they run on after the resume, and the ones with neither do not.
    /// </summary>
    /// <remarks>
    /// The records that take over are among the ones that themselves reach past the instant, in the order the clip
    /// ranks them. A temp with no end and no rate is among them with its copy, though the end of the copy would stop
    /// it too. Records of one stream that all start at the instant take over from the last to the first, each one only
    /// when those after it are ended. To end such records can make an open temp of another stream stop later, so the
    /// look-up is repeated on the records as ended until it finds none.
    /// </remarks>
    public static List<TempBasal> RecordsDeliveringAt(
        IEnumerable<TempBasal> tempBasals, PumpSuspensions suspensions, long atMills)
    {
        var records = tempBasals.ToList();
        var asEnded = records.ToList();
        var delivering = new List<TempBasal>();
        while (RecordsReachingPast(asEnded, suspensions, atMills) is { Count: > 0 } found)
        {
            var ended = found.ToHashSet<TempBasal>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < asEnded.Count; i++)
            {
                if (ended.Contains(asEnded[i]))
                    asEnded[i] = asEnded[i].WithSpan(asEnded[i].StartMills, atMills);
            }

            delivering.AddRange(found);
        }

        return delivering;
    }

    private static List<TempBasal> RecordsReachingPast(
        List<TempBasal> tempBasals, PumpSuspensions suspensions, long atMills)
    {
        var suspendedSince = OverlappingAsOne([.. suspensions.Until(atMills + 1)])
            .Where(s => s.Start <= atMills && s.End > atMills)
            .Select(s => (long?)s.Start)
            .FirstOrDefault();
        var next = new PriorityQueue<Stack<RankedTemp>, (TempKind Kind, bool IsSuspended, int Rank)>();
        foreach (var stream in RankedTemps(tempBasals, suspensions, atMills + 1).GroupBy(t => t.Rank))
            Enqueue(new Stack<RankedTemp>(stream.Where(Reaches)));

        var delivering = new List<TempBasal>();
        while (next.TryDequeue(out var temps, out var order)
            && !(suspendedSince is not null && order.Kind == TempKind.OpenUnknown))
        {
            delivering.Add(temps.Pop().Temp);
            Enqueue(temps);
        }

        return delivering;

        void Enqueue(Stack<RankedTemp> temps)
        {
            if (temps.TryPeek(out var last))
                next.Enqueue(temps, (last.Kind, last.Kind == TempKind.EndedUnknown && suspendedSince > last.Temp.StartMills, last.Rank));
        }

        bool Reaches(RankedTemp t) => t.Temp.StartMills == atMills
            ? t.Temp.EndMills is null || t.Temp.EndMills > atMills
            : t.Temp.StartMills < atMills && t.End > atMills;
    }

    /// <summary>What a record says of its delivery, in the order the kinds take the time they share.</summary>
    private enum TempKind
    {
        Known,
        EndedUnknown,
        OpenUnknown,
    }

    /// <param name="Temp">The record.</param>
    /// <param name="End">Where it stops, before what other records cover is taken off.</param>
    /// <param name="Rank">The place of its stream, the winning one first.</param>
    /// <param name="Kind">Whether its rate is known, and if not, whether it has an end.</param>
    private readonly record struct RankedTemp(TempBasal Temp, long End, int Rank, TempKind Kind);

    /// <summary>Every record, stream by stream in the order <see cref="ClipOverlappingTempBasals"/> ranks them, each stream by start.</summary>
    private static IEnumerable<RankedTemp> RankedTemps(
        IEnumerable<TempBasal> tempBasals, PumpSuspensions suspensions, long untilMills)
    {
        var streams = tempBasals
            .GroupBy(TempBasalStreamKey)
            .Select(g => (g.Key, Temps: g.OrderBy(tb => tb.StartMills).ThenBy(tb => tb.EndMills != tb.StartMills).ThenBy(tb => tb.DeliveredRate() is not null).ToList()))
            .OrderByDescending(s => s.Temps.Any(IsLoopTemp))
            .ThenByDescending(s => s.Temps.Any(IsAidUploaderTemp))
            .ThenBy(s => s.Temps.Any(tb => tb.OriginEvidence == TempBasalOriginEvidence.OtherDevice))
            .ThenByDescending(s => s.Temps.Count(tb => !tb.ContinuesABolus))
            .ThenBy(s => s.Temps[0].StartMills)
            .ThenBy(s => s.Key, StringComparer.Ordinal)
            .ToList();
        var starts = new OtherStreamStarts([.. streams.Select(s => s.Temps)]);
        for (var rank = 0; rank < streams.Count; rank++)
        {
            var sorted = streams[rank].Temps;
            var reportsOwnStarts = sorted.Exists(tb => !tb.ContinuesABolus);
            long? previous = null, latest = null;
            for (var i = 0; i < sorted.Count; i++)
            {
                var tb = sorted[i];
                if (latest < tb.StartMills)
                    previous = latest;
                var bound = tb.EndMills is null
                    ? Math.Min(untilMills, starts.OpenEndBound(rank, tb.StartMills, previous))
                    : untilMills;
                var kind = tb.DeliveredRate() is not null ? TempKind.Known
                    : tb.EndMills is null ? TempKind.OpenUnknown
                    : TempKind.EndedUnknown;
                if (kind == TempKind.OpenUnknown)
                    bound = Math.Min(bound, suspensions.NextRecordedChange(tb.StartMills));
                var declaredEnd = tb.EndMills ?? Math.Max(bound, tb.StartMills);
                var end = i == sorted.Count - 1 ? declaredEnd : Math.Min(declaredEnd, sorted[i + 1].StartMills);
                yield return new RankedTemp(tb, end, rank, kind);
                if (tb.EndMills != tb.StartMills && !(reportsOwnStarts && tb.ContinuesABolus))
                    latest = tb.StartMills;
            }
        }
    }

    /// <summary>
    /// The part of each delivered piece (<see cref="ClipOverlappingTempBasals"/>) that lies inside
    /// the window from <paramref name="startDate"/> to <paramref name="untilMills"/>. Every figure
    /// computed over a window reads temp basals through this, so a temp that straddles either edge
    /// counts only the time it ran inside.
    /// </summary>
    /// <remarks>
    /// A reader fetches from <see cref="TempBasalReadStart"/>, so a temp that began before the window
    /// is in the input.
    /// </remarks>
    public static List<TempBasal> DeliveredWithin(
        IEnumerable<TempBasal> tempBasals, PumpSuspensions suspensions, DateTime startDate, long untilMills)
    {
        var startMills = startDate.ToMills();
        var result = new List<TempBasal>();
        foreach (var tb in ClipOverlappingTempBasals(tempBasals, suspensions, untilMills))
        {
            var start = Math.Max(tb.StartMills, startMills);
            var end = Math.Min(tb.EndMills!.Value, untilMills);
            if (end <= start)
                continue;
            result.Add(start == tb.StartMills && end == tb.EndMills ? tb : tb.WithSpan(start, end));
        }

        return result;
    }

    /// <summary><see cref="DeliveredWithin"/> with where the window starts, for what pairs a meal in it.</summary>
    public static DeliveredTempBasals DeliveredTempBasalsWithin(
        IEnumerable<TempBasal> tempBasals, PumpSuspensions suspensions, DateTime startDate, long untilMills) =>
        new(DeliveredWithin(tempBasals, suspensions, startDate, untilMills), startDate.ToMills());

    /// <summary>The time of <paramref name="suspensions"/>, in start order. Two that only touch stay two.</summary>
    private static List<MillsInterval> OverlappingAsOne(List<TempBasal> suspensions)
    {
        var stretches = new List<MillsInterval>(suspensions.Count);
        foreach (var suspension in suspensions)
        {
            var (start, end) = (suspension.StartMills, suspension.EndMills!.Value);
            if (stretches.Count > 0 && start < stretches[^1].End)
                stretches[^1] = stretches[^1] with { End = Math.Max(stretches[^1].End, end) };
            else
                stretches.Add(new MillsInterval(start, end));
        }
        return stretches;
    }

    private static bool IsLoopTemp(TempBasal tb) =>
        tb.OriginEvidence == TempBasalOriginEvidence.Snapshot
        || tb.ApsSnapshotId is not null && tb.OriginEvidence != TempBasalOriginEvidence.OtherDevice;

    private static bool IsAidUploaderTemp(TempBasal tb)
    {
        var uploader = TempBasalOriginProvenance.UploaderOf(tb.Device, tb.App, tb.LegacyId);
        return TempBasalOriginProvenance.IsAidUploader(uploader, uploader)
            || TempBasalOriginProvenance.IsAidUploader(tb.Device, app: null);
    }

    /// <summary>
    /// The insulin (U) a delivered temp basal from <see cref="ClipOverlappingTempBasals"/> gave.
    /// Null when the rate is unknown.
    /// </summary>
    public static double? GetTempBasalInsulin(TempBasal delivered) =>
        delivered.DeliveredRate() * ((delivered.EndMills!.Value - delivered.StartMills) / (1000.0 * 60 * 60));

    /// <summary>
    /// Calculate comprehensive insulin delivery statistics. Algorithm boluses are bolus insulin;
    /// basal comes from TempBasals and basal injections.
    /// </summary>
    public InsulinDeliveryStatistics CalculateInsulinDeliveryStatistics(
        IEnumerable<Bolus> boluses,
        IEnumerable<Bolus> algorithmBoluses,
        IEnumerable<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        IEnumerable<CarbIntake> carbIntakes,
        DateTime startDate,
        DateTime endDate,
        long untilMills,
        IEnumerable<BasalInjection>? basalInjections = null
    )
    {
        // A period with any piece of no known split has none: a split of part of it would read as the whole.
        var tempBasalInsulin = 0.0;
        var scheduledBasalInsulin = 0.0;
        var additionalBasalInsulin = 0.0;
        var extendedBolusInsulin = 0.0;
        var splitKnown = true;
        var counted = new List<TempBasal>();
        var delivered = DeliveredTempBasalsWithin(tempBasals, suspensions, startDate, untilMills);
        foreach (var tb in delivered.Pieces)
        {
            var split = DeliveredPieceSplit.Of(tb);
            if (split.Insulin <= 0)
                continue;

            tempBasalInsulin += split.Basal;
            scheduledBasalInsulin += split.Scheduled;
            additionalBasalInsulin += split.Additional;
            extendedBolusInsulin += split.Bolus;
            splitKnown &= split.Known;

            if (tb.Device != ScheduledBasalFillDevice)
                counted.Add(tb);
        }

        var temps = new DistinctTempBasals(tempBasals).Of(counted);
        var extendedBolusCount = temps.Count(pieces =>
            pieces.Any(tb => tb.Origin == TempBasalOrigin.ExtendedBolus && !tb.ContinuesABolus
                && DeliveredPieceSplit.Of(tb) is { Known: true } or { Bolus: > 0 }));

        var stats = CalculateBolusDeliveryStatistics(
            boluses, algorithmBoluses, carbIntakes, startDate, endDate, extendedBolusInsulin,
            ExtendedBolusDoses(delivered));

        // Sum basal injections (MDI long-acting insulin) — these are scheduled baseline coverage
        var basalInjectionInsulin = 0.0;
        var basalInjectionCount = 0;
        if (basalInjections != null)
        {
            foreach (var bi in basalInjections)
            {
                if (bi.Units > 0)
                {
                    basalInjectionInsulin += bi.Units;
                    basalInjectionCount++;
                }
            }
        }
        scheduledBasalInsulin += basalInjectionInsulin;

        var totalBasal = tempBasalInsulin + basalInjectionInsulin;
        var totalInsulin = stats.TotalBolus + totalBasal;

        stats.TotalBasal = ScaledRounding.Round(totalBasal, 2);
        stats.ScheduledBasal = splitKnown ? ScaledRounding.Round(scheduledBasalInsulin, 2) : null;
        stats.AdditionalBasal = splitKnown ? ScaledRounding.Round(additionalBasalInsulin, 2) : null;
        stats.TotalInsulin = ScaledRounding.Round(totalInsulin, 2);
        stats.Tdd = ScaledRounding.Round(totalInsulin / stats.WindowDays, 1);
        stats.TotalBasalPerDay = ScaledRounding.Round(totalBasal / stats.WindowDays, 2);
        stats.ScheduledBasalPerDay = splitKnown ? ScaledRounding.Round(scheduledBasalInsulin / stats.WindowDays, 2) : null;
        stats.BasalPercent =
            totalInsulin > 0 ? ScaledRounding.Round(totalBasal / totalInsulin * 100, 1) : 0;
        stats.BolusPercent =
            totalInsulin > 0 ? ScaledRounding.Round(stats.TotalBolus / totalInsulin * 100, 1) : 0;
        stats.BasalInjectionInsulin = ScaledRounding.Round(basalInjectionInsulin, 2);
        stats.BasalInjectionCount = basalInjectionCount;
        stats.BasalCount = temps.Count - extendedBolusCount + basalInjectionCount;
        stats.InsulinEventCount =
            stats.ManualBolusCount + stats.AutomaticBolusCount + stats.BasalCount + extendedBolusCount;

        return stats;
    }

    /// <summary>
    /// The insulin of each piece of <paramref name="delivered"/> (<see cref="DeliveredWithin"/>) on each local day it ran
    /// in, by the time it ran there. A piece that gave none has no part.
    /// </summary>
    public static IEnumerable<DeliveredDayPart> ByLocalDay(IEnumerable<TempBasal> delivered, TimeZoneInfo timeZone)
    {
        foreach (var piece in delivered)
        {
            var split = DeliveredPieceSplit.Of(piece);
            if (split.Insulin <= 0)
                continue;

            var (start, end) = (piece.StartMills, piece.EndMills!.Value);
            var (_, dayStarts) = LocalSlotBinning.DayStarts(start, end, timeZone);
            for (var day = 0; day < dayStarts.Length - 1; day++)
            {
                var (from, to) = (Math.Max(start, dayStarts[day]), Math.Min(end, dayStarts[day + 1]));
                if (to <= from)
                    continue;
                var share = (double)(to - from) / (end - start);
                yield return new DeliveredDayPart(
                    from, split.Basal * share, split.Bolus * share, piece.Device == ScheduledBasalFillDevice);
            }
        }
    }

    /// <summary>
    /// The average daily total over the days before <paramref name="today"/>. The day in progress is left out of the sum
    /// and of the count, since part of a day read as a whole one lowers the average. Null when no day is complete, or
    /// when the complete ones total nothing.
    /// </summary>
    /// <param name="days">Every day of the period, one with nothing recorded at 0.</param>
    /// <param name="today">The person's local date.</param>
    public static double? CompleteDayAverage(IEnumerable<(DateOnly Day, double Total)> days, DateOnly today)
    {
        var complete = days.Where(d => d.Day < today).Select(d => d.Total).ToList();
        var total = complete.Sum();
        return total > 0 ? total / complete.Count : null;
    }

    /// <summary>
    /// Calculate daily basal/bolus ratio breakdown. Algorithm boluses count as bolus, alongside manual boluses.
    /// Each day also carries its carbohydrate total when <paramref name="carbIntakes"/> is given.
    /// A delivered temp basal that runs across local midnight counts to each day it runs in, by the
    /// time it ran there.
    /// </summary>
    public DailyBasalBolusRatioResponse CalculateDailyBasalBolusRatios(
        IEnumerable<Bolus> boluses,
        IEnumerable<Bolus> algorithmBoluses,
        IEnumerable<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        DateTime startDate,
        long untilMills,
        TimeZoneInfo userTimeZone,
        IEnumerable<BasalInjection>? basalInjections = null,
        IEnumerable<CarbIntake>? carbIntakes = null
    )
    {
        var tz = userTimeZone;
        var bolusList = boluses.ToList();
        var dailyData = new Dictionary<string, (double Basal, double Manual, double Automatic, double Carbs)>();

        void Accumulate(long mills, double basal, double manual, double automatic, double carbs = 0)
        {
            var dateKey = MillsToLocalDateString(mills, tz);
            dailyData.TryGetValue(dateKey, out var current);
            dailyData[dateKey] = (
                current.Basal + basal,
                current.Manual + manual,
                current.Automatic + automatic,
                current.Carbs + carbs);
        }

        foreach (var bolus in bolusList)
        {
            if (bolus.Insulin <= 0 || bolus.Mills <= 0)
                continue;

            Accumulate(bolus.Mills, 0, bolus.Insulin, 0);
        }

        foreach (var part in ByLocalDay(DeliveredWithin(tempBasals, suspensions, startDate, untilMills), tz))
            Accumulate(part.StartMills, part.Basal, part.Bolus, 0);

        foreach (var ab in algorithmBoluses)
        {
            if (ab.Insulin <= 0 || ab.Mills <= 0)
                continue;

            Accumulate(ab.Mills, 0, 0, ab.Insulin);
        }

        // Process basal injections (MDI long-acting insulin — treated as basal)
        if (basalInjections != null)
        {
            foreach (var bi in basalInjections)
            {
                if (bi.Units <= 0)
                    continue;

                Accumulate(bi.Mills, bi.Units, 0, 0);
            }
        }

        // Process carb intakes. A day with carbs but no insulin still gets a row, so the carb
        // line has no gaps, but it doesn't count towards DaysWithData or the averages.
        if (carbIntakes != null)
        {
            foreach (var carb in carbIntakes)
            {
                if (carb.Carbs <= 0 || carb.Mills <= 0)
                    continue;

                Accumulate(carb.Mills, 0, 0, 0, carb.Carbs);
            }
        }

        // Build response
        var sortedDates = dailyData.Keys.OrderBy(d => d).ToList();
        var result = new DailyBasalBolusRatioResponse
        {
            DailyData = new List<DailyBasalBolusRatioData>(),
            DaysWithData = sortedDates.Count(d => dailyData[d].Basal + dailyData[d].Manual + dailyData[d].Automatic > 0),
        };

        double totalBasal = 0;
        double totalBolus = 0;

        foreach (var dateKey in sortedDates)
        {
            var (basal, manual, automatic, carbs) = dailyData[dateKey];
            var bolus = manual + automatic;
            var total = basal + bolus;
            var basalPercent = total > 0 ? (basal / total) * 100 : 0;
            var bolusPercent = total > 0 ? (bolus / total) * 100 : 0;

            var displayDate = DateOnly
                .ParseExact(dateKey, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                .ToString("MMM d", CultureInfo.InvariantCulture);

            result.DailyData.Add(
                new DailyBasalBolusRatioData
                {
                    Date = dateKey,
                    DisplayDate = displayDate,
                    Basal = ScaledRounding.Round(basal, 2),
                    Bolus = ScaledRounding.Round(bolus, 2),
                    ManualBolus = ScaledRounding.Round(manual, 2),
                    AutomaticBolus = ScaledRounding.Round(automatic, 2),
                    Total = ScaledRounding.Round(total, 2),
                    BasalPercent = ScaledRounding.Round(basalPercent, 1),
                    BolusPercent = ScaledRounding.Round(bolusPercent, 1),
                    Carbs = ScaledRounding.Round(carbs, 1),
                }
            );

            totalBasal += basal;
            totalBolus += bolus;
        }

        var grandTotal = totalBasal + totalBolus;
        result.AverageBasalPercent =
            grandTotal > 0 ? ScaledRounding.Round((totalBasal / grandTotal) * 100, 1) : 0;
        result.AverageBolusPercent =
            grandTotal > 0 ? ScaledRounding.Round((totalBolus / grandTotal) * 100, 1) : 0;
        result.AverageTdd =
            result.DaysWithData > 0 ? ScaledRounding.Round(grandTotal / result.DaysWithData, 1) : 0;

        return result;
    }

    /// <summary>
    /// Calculate comprehensive basal analysis statistics from TempBasals.
    /// Hourly percentiles are computed by duration-weighted overlap of each TempBasal's interval
    /// with each <paramref name="userTimeZone"/>-local hour-of-day bucket: a TempBasal that runs
    /// 13:55–14:25 local contributes 5 minutes to bucket 13 and 25 minutes to bucket 14. When
    /// <paramref name="userTimeZone"/> is null there is no local hour to bucket on, so the hourly
    /// percentiles are empty and every other figure is unaffected. <see cref="BasalStats.AvgRate"/>
    /// weights each delivered piece by the time it ran.
    /// </summary>
    public BasalAnalysisResponse CalculateBasalAnalysis(
        IEnumerable<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        DateTime startDate,
        DateTime endDate,
        long untilMills,
        TimeZoneInfo? userTimeZone = null,
        IEnumerable<BasalInjection>? basalInjections = null,
        bool extendedBolusIsBasal = false
    )
    {
        var tempBasalList = DeliveredWithin(tempBasals, suspensions, startDate, untilMills);
        var recordedTempBasals = DeliveredWithin(tempBasals, PumpSuspensions.None, startDate, untilMills);
        var injectionPieces = BasalInjectionsDeliveredWithin(basalInjections ?? [], startDate, untilMills);
        var dayCount = WindowDays(startDate, endDate);

        var allRates = new List<double>();
        double totalDelivered = 0;
        double rateTimeMs = 0;
        long totalDurationMs = 0;
        int highTempCount = 0;
        int lowTempCount = 0;
        int zeroTempCount = 0;

        // Each bucket holds (rate, durationMs) pairs for weighted percentile calculation.
        var hourlyRates = new List<(double Rate, long WeightMs)>[24];
        for (int h = 0; h < 24; h++) hourlyRates[h] = new();

        if (!extendedBolusIsBasal)
            tempBasalList = [.. tempBasalList.Select(BasalPartOf)];

        foreach (var segment in ConcurrentRates(tempBasalList, injectionPieces))
        {
            allRates.Add(segment.Rate);
            var durationMs = segment.End - segment.Start;
            totalDelivered += segment.Rate * (durationMs / (1000.0 * 60 * 60));
            rateTimeMs += segment.Rate * durationMs;
            totalDurationMs += durationMs;

            if (userTimeZone is not null)
                DistributeAcrossHourOfDay(segment.Start, segment.End, segment.Rate, userTimeZone, hourlyRates);
        }

        var distinct = new DistinctTempBasals(tempBasals);
        var temps = distinct.Of(recordedTempBasals.Where(tb =>
            tb.DeliveredRate() is not null
            && tb.Origin is not (TempBasalOrigin.Scheduled or TempBasalOrigin.Inferred or TempBasalOrigin.ExtendedBolus)));
        foreach (var temp in temps.Select(pieces => pieces
            .OrderByDescending(tb => tb.ScheduledRate.HasValue)
            .ThenByDescending(tb => tb.EndMills - tb.StartMills)
            .First()))
        {
            var rate = temp.DeliveredRate()!.Value;
            if (rate == 0)
            {
                zeroTempCount++;
            }
            else if (temp.ScheduledRate is { } scheduled)
            {
                if (rate > scheduled) highTempCount++;
                else if (rate < scheduled) lowTempCount++;
            }
        }

        var heldRates = ConcurrentRates([.. tempBasalList.Where(tb => !tb.IsMomentary || tb.Device == ScheduledBasalFillDevice)], injectionPieces).Select(s => s.Rate);
        var maxRate = heldRates.DefaultIfEmpty().Max() is > 0 and var held ? held : allRates.DefaultIfEmpty().Max();

        var basalStats = new BasalStats
        {
            Count = distinct.Of(recordedTempBasals).Count + injectionPieces.Count,
            AvgRate = totalDurationMs > 0 ? ScaledRounding.Round(rateTimeMs / totalDurationMs, 2) : 0,
            MinRate = allRates.Count > 0 ? ScaledRounding.Round(allRates.Min(), 2) : 0,
            MaxRate = ScaledRounding.Round(maxRate, 2),
            TotalDelivered = ScaledRounding.Round(totalDelivered, 2),
            TotalDeliveredPerDay = ScaledRounding.Round(totalDelivered / dayCount, 2),
        };

        var tempBasalInfo = new TempBasalInfo
        {
            Total = temps.Count,
            PerDay = dayCount > 0 ? ScaledRounding.Round(temps.Count / (double)dayCount, 1) : 0,
            HighTemps = highTempCount,
            LowTemps = lowTempCount,
            ZeroTemps = zeroTempCount,
        };

        var hourlyPercentiles = new List<HourlyBasalPercentileData>(24);
        for (int hour = 0; hour < 24; hour++)
        {
            var samples = hourlyRates[hour];
            if (samples.Count == 0)
            {
                hourlyPercentiles.Add(new HourlyBasalPercentileData { Hour = hour, Count = 0 });
                continue;
            }

            samples.Sort((a, b) => a.Rate.CompareTo(b.Rate));
            hourlyPercentiles.Add(new HourlyBasalPercentileData
            {
                Hour = hour,
                P10 = ScaledRounding.Round(WeightedPercentile(samples, 10), 2),
                P25 = ScaledRounding.Round(WeightedPercentile(samples, 25), 2),
                Median = ScaledRounding.Round(WeightedPercentile(samples, 50), 2),
                P75 = ScaledRounding.Round(WeightedPercentile(samples, 75), 2),
                P90 = ScaledRounding.Round(WeightedPercentile(samples, 90), 2),
                Count = samples.Count,
            });
        }

        return new BasalAnalysisResponse
        {
            Stats = basalStats,
            TempBasalInfo = tempBasalInfo,
            HourlyPercentiles = userTimeZone is null ? [] : hourlyPercentiles,
            WindowDays = dayCount,
            StartDate = startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            EndDate = endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
    }

    /// <summary><paramref name="piece"/> at the rate of its basal alone (<see cref="DeliveredPieceSplit"/>).</summary>
    private static TempBasal BasalPartOf(TempBasal piece)
    {
        var split = DeliveredPieceSplit.Of(piece);
        if (split.Bolus <= 0)
            return piece;
        var basal = piece.WithSpan(piece.StartMills, piece.EndMills!.Value);
        basal.Rate = split.Basal / ((piece.EndMills!.Value - piece.StartMills) / (double)LocalSlotBinning.HourMs);
        return basal;
    }

    /// <summary>
    /// The rate delivered at each instant where pump pieces or injection pieces run: the sum of the
    /// pieces running then, as one segment per span between any two piece boundaries. Neither list
    /// overlaps itself, so where only one runs its pieces come back unchanged. A piece of unknown
    /// rate is left out.
    /// </summary>
    private static List<RateSegment> ConcurrentRates(List<TempBasal> pumpPieces, List<TempBasal> injectionPieces)
    {
        static List<RateSegment> Known(List<TempBasal> pieces) =>
            [.. pieces.Where(p => p.DeliveredRate().HasValue)
                .Select(p => new RateSegment(p.StartMills, p.EndMills!.Value, p.DeliveredRate()!.Value))];

        var pump = Known(pumpPieces);
        var injections = Known(injectionPieces);
        if (injections.Count == 0) return pump;
        if (pump.Count == 0) return injections;

        var boundaries = pump.Concat(injections)
            .SelectMany(s => new[] { s.Start, s.End })
            .Distinct()
            .Order()
            .ToList();
        var result = new List<RateSegment>();
        int p = 0, i = 0;
        for (var b = 0; b + 1 < boundaries.Count; b++)
        {
            var (start, end) = (boundaries[b], boundaries[b + 1]);
            while (p < pump.Count && pump[p].End <= start) p++;
            while (i < injections.Count && injections[i].End <= start) i++;
            var inPump = p < pump.Count && pump[p].Start <= start;
            var inInjection = i < injections.Count && injections[i].Start <= start;
            if (inPump || inInjection)
                result.Add(new RateSegment(start, end,
                    (inPump ? pump[p].Rate : 0) + (inInjection ? injections[i].Rate : 0)));
        }

        return result;
    }

    /// <inheritdoc />
    public HourlyInsulinDeliveryResponse CalculateHourlyInsulinDelivery(
        IEnumerable<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        IEnumerable<Bolus> boluses,
        IEnumerable<Bolus> algorithmBoluses,
        DateTime startDate,
        DateTime endDate,
        long untilMills,
        TimeZoneInfo userTimeZone,
        IEnumerable<BasalInjection>? basalInjections = null,
        IEnumerable<BasalSegment>? profileBasalSegments = null)
    {
        var tz = userTimeZone;

        var scheduledBasal = new double[24];
        var tempBasal = new double[24];
        var manualBolus = new double[24];
        var automaticBolus = new double[24];
        var counts = new int[24];
        var manualBolusCounts = new int[24];

        // Basal and bolus averages get separate denominators: profile-derived
        // scheduled segments can tile the whole requested window, and dividing
        // the (much sparser) bolus days by that span would understate them.
        var basalDays = new HashSet<DateOnly>();
        var bolusDays = new HashSet<DateOnly>();

        var pumpPieces = DeliveredWithin(tempBasals, suspensions, startDate, untilMills);
        var injectionPieces = BasalInjectionsDeliveredWithin(basalInjections ?? [], startDate, untilMills);
        foreach (var tb in pumpPieces.Concat(injectionPieces))
        {
            if (tb.DeliveredRate() is null)
                continue;

            // Categorize whole segments by origin: what was delivered while a
            // temp adjustment was active counts as temp, the rest as scheduled.
            var target = tb.Origin is TempBasalOrigin.Scheduled or TempBasalOrigin.Inferred
                ? scheduledBasal
                : tempBasal;

            var split = DeliveredPieceSplit.Of(tb);
            var spanHours = (tb.EndMills!.Value - tb.StartMills) / (double)LocalSlotBinning.HourMs;
            DistributeInsulinAcrossHourOfDay(
                tb.StartMills, tb.EndMills!.Value, split.Basal / spanHours, tz, target, basalDays);
            if (split.Bolus > 0)
                DistributeInsulinAcrossHourOfDay(
                    tb.StartMills, tb.EndMills!.Value, split.Bolus / spanHours, tz, manualBolus, bolusDays);
        }

        var countedStarts = new DistinctTempBasals(tempBasals).Of(pumpPieces.Where(tb => tb.DeliveredRate() is not null))
            .Select(pieces => pieces.Min(tb => tb.StartMills))
            .Concat(injectionPieces.Select(tb => tb.StartMills));
        foreach (var start in countedStarts)
            counts[LocalHourOfDay(start, tz)]++;

        foreach (var b in boluses.Where(b => b.Insulin > 0))
        {
            var hour = LocalHourOfDay(b.Mills, tz);
            AddBolusAcrossHourOfDay(b, tz, manualBolus);
            manualBolusCounts[hour]++;
            counts[hour]++;
            bolusDays.Add(LocalSlotBinning.LocalDay(b.Mills, tz));
        }

        foreach (var ab in algorithmBoluses.Where(ab => ab.Insulin > 0))
        {
            var hour = LocalHourOfDay(ab.Mills, tz);
            AddBolusAcrossHourOfDay(ab, tz, automaticBolus);
            counts[hour]++;
            bolusDays.Add(LocalSlotBinning.LocalDay(ab.Mills, tz));
        }

        var profileUnits = new double[24];
        var profileHours = new double[24];
        foreach (var segment in profileBasalSegments ?? [])
        {
            LocalSlotBinning.Distribute(segment.StartMills, segment.EndMills, tz, 60, (localStart, sliceMs) =>
            {
                profileUnits[localStart.Hour] += segment.UnitsPerHour * sliceMs / LocalSlotBinning.HourMs;
                profileHours[localStart.Hour] += (double)sliceMs / LocalSlotBinning.HourMs;
            });
        }

        // Average each component over the days that actually have its data, not
        // the requested window: a period extending before the first record must
        // not dilute (or, combined with gap-fill, distort) the daily pattern.
        var basalDayCount = Math.Max(1, basalDays.Count);
        var bolusDayCount = Math.Max(1, bolusDays.Count);

        var hours = new List<HourlyInsulinDeliveryPoint>(24);
        var exactBasal = new double[24];
        var exactTotal = new double[24];
        for (int hour = 0; hour < 24; hour++)
        {
            exactBasal[hour] = (scheduledBasal[hour] + tempBasal[hour]) / basalDayCount;
            exactTotal[hour] = exactBasal[hour]
                + (manualBolus[hour] + automaticBolus[hour]) / bolusDayCount;
            var avgScheduled = ScaledRounding.Round(scheduledBasal[hour] / basalDayCount, 2);
            var avgTemp = ScaledRounding.Round(tempBasal[hour] / basalDayCount, 2);
            var avgManual = ScaledRounding.Round(manualBolus[hour] / bolusDayCount, 2);
            var avgAutomatic = ScaledRounding.Round(automaticBolus[hour] / bolusDayCount, 2);
            hours.Add(new HourlyInsulinDeliveryPoint
            {
                Hour = hour,
                ScheduledBasal = avgScheduled,
                TempBasal = avgTemp,
                Basal = ScaledRounding.Round(avgScheduled + avgTemp, 2),
                ManualBolus = avgManual,
                ManualBolusesPerDay = ScaledRounding.Round((double)manualBolusCounts[hour] / bolusDayCount, 2),
                AutomaticBolus = avgAutomatic,
                Total = ScaledRounding.Round(avgScheduled + avgTemp + avgManual + avgAutomatic, 2),
                Count = counts[hour],
                ProfileBasalRate = profileHours[hour] > 0
                    ? ScaledRounding.Round(profileUnits[hour] / profileHours[hour], 2)
                    : 0,
            });
        }

        var allDays = new HashSet<DateOnly>(basalDays);
        allDays.UnionWith(bolusDays);

        return new HourlyInsulinDeliveryResponse
        {
            Hours = hours,
            TotalDeliveryPeriods = BuildPeriodBreakdown(exactTotal),
            BasalPeriods = BuildPeriodBreakdown(exactBasal),
            DaysWithData = allDays.Count,
            StartDate = startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            EndDate = endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// Takes the unrounded hourly averages: summing the rounded points would drift by up to half a
    /// hundredth per hour. Rounds once, at each block.
    /// </summary>
    private static InsulinDeliveryPeriodBreakdown BuildPeriodBreakdown(double[] hourly)
    {
        var morning = hourly[6..12].Sum();
        var afternoon = hourly[12..18].Sum();
        var eveningNight = hourly[18..].Sum() + hourly[..6].Sum();
        var daily = morning + afternoon + eveningNight;

        static InsulinDeliveryPeriodTotal Period(double units, double daily) => new()
        {
            Units = ScaledRounding.Round(units, 2),
            Percent = daily > 0 ? ScaledRounding.Round(units / daily * 1000, 0) / 10 : 0,
        };

        return new InsulinDeliveryPeriodBreakdown
        {
            Morning = Period(morning, daily),
            Afternoon = Period(afternoon, daily),
            EveningNight = Period(eveningNight, daily),
            DailyTotal = ScaledRounding.Round(daily, 2),
        };
    }

    /// <summary>
    /// Adds a constant-rate delivery interval's insulin into per-local-hour-of-day
    /// buckets, sliced by <see cref="LocalSlotBinning.Distribute(long, long, TimeZoneInfo, int, Action{DateTime, long})"/>. Also records the local
    /// days the interval touches.
    /// </summary>
    private static void DistributeInsulinAcrossHourOfDay(
        long startMills,
        long endMills,
        double rate,
        TimeZoneInfo tz,
        double[] insulinBuckets,
        HashSet<DateOnly> localDays)
    {
        LocalSlotBinning.Distribute(startMills, endMills, tz, 60, (localStart, sliceMs) =>
        {
            insulinBuckets[localStart.Hour] += rate * sliceMs / LocalSlotBinning.HourMs;
            localDays.Add(DateOnly.FromDateTime(localStart));
        });
    }

    /// <summary>
    /// Adds a bolus's insulin to the local hours of day it was given in (<see cref="BolusDelivery"/>). All of it is
    /// added, also what is given after the window or not yet, since every total counts a bolus whole where it starts.
    /// </summary>
    private static void AddBolusAcrossHourOfDay(Bolus bolus, TimeZoneInfo tz, double[] insulinBuckets)
    {
        var delivery = BolusDelivery.Of(bolus);
        insulinBuckets[LocalHourOfDay(delivery.StartMills, tz)] += delivery.AtStart;
        LocalSlotBinning.Distribute(delivery.StartMills, delivery.EndMills, tz, 60, (localStart, sliceMs) =>
            insulinBuckets[localStart.Hour] += delivery.Extended * sliceMs / delivery.ExtendedMs);
    }

    private static int LocalHourOfDay(long mills, TimeZoneInfo tz) => LocalSlotBinning.LocalTime(mills, tz).Hour;

    /// <summary>
    /// Adds (rate, overlapMs) entries to each local hour-of-day bucket the interval crosses,
    /// sliced by <see cref="LocalSlotBinning.Distribute(long, long, TimeZoneInfo, int, Action{DateTime, long})"/>.
    /// </summary>
    private static void DistributeAcrossHourOfDay(
        long startMills,
        long endMills,
        double rate,
        TimeZoneInfo tz,
        List<(double Rate, long WeightMs)>[] buckets)
    {
        LocalSlotBinning.Distribute(startMills, endMills, tz, 60,
            (localStart, sliceMs) => buckets[localStart.Hour].Add((rate, sliceMs)));
    }

    /// <summary>
    /// Nearest-rank weighted percentile over duration-weighted samples — returns the rate of the
    /// sample whose cumulative weight first reaches the target fraction of total weight. Suitable
    /// for piecewise-constant rate timelines where interpolating between two distinct rates would
    /// invent a value the user never actually delivered. Input must be pre-sorted by <c>Rate</c>
    /// ascending. Returns 0 for empty input.
    /// </summary>
    private static double WeightedPercentile(
        List<(double Rate, long WeightMs)> sortedByRate,
        double percentile)
    {
        if (sortedByRate.Count == 0) return 0;

        long totalWeight = 0;
        for (int i = 0; i < sortedByRate.Count; i++) totalWeight += sortedByRate[i].WeightMs;
        if (totalWeight == 0) return sortedByRate[0].Rate;

        double target = percentile / 100.0 * totalWeight;
        long cumulative = 0;
        for (int i = 0; i < sortedByRate.Count; i++)
        {
            cumulative += sortedByRate[i].WeightMs;
            if (cumulative >= target) return sortedByRate[i].Rate;
        }
        return sortedByRate[^1].Rate;
    }

    #endregion

    #region Formatting Utilities

    /// <summary>
    /// Format percentage values for display
    /// </summary>
    /// <param name="value">Percentage value</param>
    /// <returns>Formatted percentage string</returns>
    public string FormatPercentageDisplay(double value)
    {
        return value.ToString("F1");
    }

    /// <summary>
    /// Round insulin values to pump precision (typically 0.05 units)
    /// </summary>
    /// <param name="value">Insulin value</param>
    /// <param name="step">Precision step (default 0.05)</param>
    /// <returns>Rounded insulin value</returns>
    public double RoundInsulinToPumpPrecision(double value, double step = 0.05)
    {
        return Math.Round(value / step) * step;
    }

    #endregion

    #region Validation

    /// <summary>
    /// Validate treatment data for completeness and consistency
    /// </summary>
    /// <param name="treatment">Treatment to validate</param>
    /// <returns>True if treatment data is valid</returns>
    public bool ValidateTreatmentData(Treatment treatment)
    {
        // Basic validation
        if (treatment.Timestamp == null || string.IsNullOrEmpty(treatment.Id))
            return false;

        // Check for at least one meaningful value
        if (
            !treatment.Insulin.HasValue
            && !treatment.Carbs.HasValue
            && !treatment.Protein.HasValue
            && !treatment.Fat.HasValue
        )
        {
            return false;
        }

        // Validate numeric values
        if (
            treatment.Insulin.HasValue
            && (double.IsNaN(treatment.Insulin.Value) || treatment.Insulin.Value < 0)
        )
            return false;
        if (
            treatment.Carbs.HasValue
            && (double.IsNaN(treatment.Carbs.Value) || treatment.Carbs.Value < 0)
        )
            return false;
        if (
            treatment.Protein.HasValue
            && (double.IsNaN(treatment.Protein.Value) || treatment.Protein.Value < 0)
        )
            return false;
        if (
            treatment.Fat.HasValue && (double.IsNaN(treatment.Fat.Value) || treatment.Fat.Value < 0)
        )
            return false;

        return true;
    }

    /// <summary>
    /// Filter and clean treatment data
    /// </summary>
    /// <param name="treatments">Collection of treatments to clean</param>
    /// <returns>Cleaned collection of treatments</returns>
    public IEnumerable<Treatment> CleanTreatmentData(IEnumerable<Treatment> treatments)
    {
        return treatments.Where(ValidateTreatmentData);
    }

    #endregion

    #region Unit Conversions

    /// <summary>
    /// Convert mmol/L to mg/dL
    /// </summary>
    /// <param name="mmol">Glucose value in mmol/L</param>
    /// <returns>Glucose value in mg/dL</returns>
    public double MmolToMGDL(double mmol)
    {
        return Math.Round(mmol * GlucoseConstants.MgdlPerMmol);
    }

    #endregion

    #region Comprehensive Analytics

    /// <summary>
    /// Master glucose analytics function that calculates comprehensive glucose metrics
    /// with sensor-specific optimizations
    /// </summary>
    /// <returns>Comprehensive glucose analytics</returns>
    public GlucoseAnalytics AnalyzeGlucoseData(
        IEnumerable<SensorGlucose> entries,
        IEnumerable<Bolus> boluses,
        IEnumerable<CarbIntake> carbIntakes,
        int windowDays,
        DiabetesPopulation population,
        DateTime? startDate = null,
        DateTime? endDate = null,
        IEnumerable<DeviceEvent>? deviceEvents = null,
        TimeZoneInfo? timeZone = null
    ) => AnalyzeGlucose(entries, boluses, carbIntakes, windowDays, population, startDate, endDate, deviceEvents, timeZone, figuresOnly: false);

    private GlucoseAnalytics AnalyzeGlucose(
        IEnumerable<SensorGlucose> entries,
        IEnumerable<Bolus> boluses,
        IEnumerable<CarbIntake> carbIntakes,
        int windowDays,
        DiabetesPopulation population,
        DateTime? startDate,
        DateTime? endDate,
        IEnumerable<DeviceEvent>? deviceEvents,
        TimeZoneInfo? timeZone,
        bool figuresOnly
    )
    {
        var thresholds = ThresholdsOf(population);
        var glucoseValues = ExtractGlucoseValues(entries).ToList();

        if (!glucoseValues.Any())
        {
            return new GlucoseAnalytics
            {
                Time = new AnalysisTime
                {
                    Start = 0,
                    End = 0,
                    TimeOfAnalysis = timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                },
                BasicStats = new BasicGlucoseStats(),
                TimeInRange = new TimeInRangeMetrics { Thresholds = CopyOf(thresholds) },
                DataQuality = new DataQuality(),
            };
        }

        var sortedEntries = InTimeOrder(entries.Where(entry => entry.Mgdl > 0));

        var basicStats = CalculateBasicStats(sortedEntries);
        var timeInRange = CalculateTimeInRange(sortedEntries, thresholds);
        var glycemicVariability = figuresOnly
            ? CalculateSpread(glucoseValues)
            : CalculateGlycemicVariability(glucoseValues, sortedEntries, timeZone);
        var dataQuality = AssessDataQuality(sortedEntries, startDate, endDate, deviceEvents);

        var timeStart = sortedEntries.FirstOrDefault()?.Mills ?? 0;
        var timeEnd = sortedEntries.LastOrDefault()?.Mills ?? 0;

        var daysOfData = DaysWithReadings(sortedEntries, timeZone);
        var reliability = AssessReliability(daysOfData, sortedEntries.Count, windowDays);

        return new GlucoseAnalytics
        {
            Time = new AnalysisTime
            {
                Start = timeStart,
                End = timeEnd,
                TimeOfAnalysis = timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            },
            BasicStats = basicStats,
            TimeInRange = timeInRange,
            GlycemicVariability = glycemicVariability,
            DataQuality = dataQuality,
            Reliability = reliability,
        };
    }

    /// <summary>
    /// A stretch longer than three cadences is a gap: two readings the sensor owed are absent.
    /// </summary>
    private const double GapCadences = 3;

    private DataQuality AssessDataQuality(
        IList<SensorGlucose> entries,
        DateTime? reportStart = null,
        DateTime? reportEnd = null,
        IEnumerable<DeviceEvent>? deviceEvents = null)
    {
        var totalReadings = entries.Count;
        var gaps = new List<DataGap>();
        var missingReadings = 0;
        double streamSpanMinutes = 0;

        // A gap is owed against the interval of the stream it falls in, as CalculateCgmActivePercent reads both.
        var sentEvery = GlucoseCoverage.IntervalMinutes([.. entries]);
        foreach (var stream in entries.Select((reading, i) => (Reading: reading, SentEvery: sentEvery[i]))
                     .GroupBy(r => CanonicalGlucoseStream.StreamKey(r.Reading), StringComparer.Ordinal))
        {
            var readings = stream.ToList();
            var intervals = GlucoseCadence.ReadingIntervals([.. readings.Select(r => r.Reading)]);

            streamSpanMinutes += intervals.Sum();

            for (int i = 0; i < intervals.Length; i++)
            {
                // Where the interval changes, the next reading of the slower side is not late.
                var cadence = Math.Max(readings[i].SentEvery, readings[i + 1].SentEvery);
                if (intervals[i] <= cadence * GapCadences)
                    continue;

                gaps.Add(new DataGap
                {
                    Start = readings[i].Reading.Mills,
                    End = readings[i + 1].Reading.Mills,
                    Duration = intervals[i],
                });

                // A gap spanning n cadences is missing n - 1 readings: the one that closed it
                // arrived.
                missingReadings += (int)(intervals[i] / cadence) - 1;
            }
        }

        var longestGap = gaps.Any() ? gaps.Max(g => g.Duration) : 0;
        var averageGap = gaps.Any() ? gaps.Average(g => g.Duration) : 0;

        // DataCompleteness: time coverage within each stream's own range (first->last reading)
        var totalGapMinutes = gaps.Sum(g => g.Duration);
        var dataCompleteness = streamSpanMinutes > 0
            ? ((streamSpanMinutes - totalGapMinutes) / streamSpanMinutes) * 100.0
            : 0;

        return new DataQuality
        {
            TotalReadings = totalReadings,
            MissingReadings = missingReadings,
            DataCompleteness = dataCompleteness,
            CgmActivePercent = CalculateCgmActivePercent(entries, reportStart, reportEnd) ?? 0,
            GapAnalysis = new GapAnalysis
            {
                // Collected a stream at a time, so put them back in the order they happened.
                Gaps = gaps.OrderBy(g => g.Start).ToList(),
                LongestGap = longestGap,
                AverageGap = averageGap,
            },
            NoiseLevel = 0,
            CalibrationEvents = 0,
            SensorWarmups = deviceEvents is null ? null : DeviceChanges.Of(LegacyConsumableKind.Sensor, deviceEvents).Count,
        };
    }

    /// <inheritdoc />
    public double? CalculateCgmActivePercent(
        IEnumerable<SensorGlucose> readings,
        DateTime? reportStart = null,
        DateTime? reportEnd = null,
        IReadOnlyCollection<CgmDeviceWindow>? cgmDevices = null)
    {
        var entries = readings as IReadOnlyList<SensorGlucose> ?? readings.ToList();
        if (entries.Count == 0)
            return null;

        var periodStart = reportStart ?? entries.Min(reading => reading.Timestamp);
        // A window ending in the future has no readings owed past now, as in UntilMills.
        var periodEnd = TimeBounds.Earlier(
            reportEnd ?? entries.Max(reading => reading.Timestamp),
            timeProvider.GetUtcNow().UtcDateTime);
        if (periodEnd <= periodStart)
            return null;

        var cadences = new Dictionary<Guid, double>();
        var windows = new List<(DateTime Start, DateTime End)>();

        if (cgmDevices is { Count: > 0 })
        {
            foreach (var device in cgmDevices)
            {
                var windowStart = TimeBounds.Later(periodStart, device.Start);
                var windowEnd = TimeBounds.Earlier(periodEnd, device.End);
                if (windowEnd <= windowStart)
                    continue;

                windows.Add((windowStart, windowEnd));
                cadences[device.DeviceId] = device.CadenceMinutes ?? GlucoseCadence.DefaultCadenceMinutes;
            }
        }
        else
        {
            windows.Add((periodStart, periodEnd));
        }

        var period = IntervalUnion.Merge(windows);
        var periodMinutes = period.Sum(window => (window.End - window.Start).TotalMinutes);
        if (periodMinutes <= 0)
            return null;

        return GlucoseCoverage.Percent(GlucoseCoverage.Credit(entries, cadences).Select(c => (c.Start, c.End)), period);
    }

    #endregion

    #region Site Change Analysis

    /// <summary>
    /// The most readings the windows around all site changes may hold together, each counted once for every
    /// window it falls in. A year of 1-minute readings with a change every two days and a week on both sides
    /// is about 3.7 million.
    /// </summary>
    internal const int MaxSiteChangeReadings = 5_000_000;

    /// <summary>
    /// Analyze glucose patterns around site changes to identify impact of site age on control
    /// </summary>
    /// <param name="entries">Glucose entries</param>
    /// <param name="deviceEvents">Device events including site changes</param>
    /// <param name="hoursBeforeChange">Hours before site change to analyze (default: 12)</param>
    /// <param name="hoursAfterChange">Hours after site change to analyze (default: 24)</param>
    /// <param name="bucketSizeMinutes">Time bucket size for averaging (default: 30)</param>
    /// <returns>Site change impact analysis with averaged glucose patterns</returns>
    public SiteChangeImpactAnalysis CalculateSiteChangeImpact(
        IEnumerable<SensorGlucose> entries,
        IEnumerable<DeviceEvent> deviceEvents,
        int hoursBeforeChange = 12,
        int hoursAfterChange = 24,
        int bucketSizeMinutes = 30
    )
    {
        var result = new SiteChangeImpactAnalysis
        {
            Thresholds = ThresholdsOf(TargetGroups.Default),
            HoursBeforeChange = hoursBeforeChange,
            HoursAfterChange = hoursAfterChange,
            BucketSizeMinutes = bucketSizeMinutes,
        };

        var siteChanges = DeviceChanges.Of(LegacyConsumableKind.Site, deviceEvents);

        result.SiteChangeCount = siteChanges.Count;

        if (DeviceChanges.AverageInterval(siteChanges).AverageDays is { } averageDays)
            result.AverageDaysBetweenChanges = ScaledRounding.Round(averageDays, 1);

        if (siteChanges.Count < 2)
        {
            result.HasSufficientData = false;
            return result;
        }

        // Convert entries to a list with timestamps for efficient lookup
        var entriesList = entries
            .Select(e => new
            {
                Entry = e,
                Mills = e.Mills,
                Glucose = e.Mgdl,
            })
            .Where(e => IsPlausibleReading(e.Glucose))
            .OrderBy(e => e.Mills)
            .ToList();

        if (entriesList.Count < 100)
        {
            result.HasSufficientData = false;
            return result;
        }

        // Calculate time buckets
        var minutesBefore = hoursBeforeChange * 60;
        var minutesAfter = hoursAfterChange * 60;
        var totalBuckets = (minutesBefore + minutesAfter) / bucketSizeMinutes;

        // Initialize bucket data structure
        var buckets = new Dictionary<int, List<SensorGlucose>>();
        for (int i = 0; i < totalBuckets; i++)
        {
            var minutesFromChange = (i * bucketSizeMinutes) - minutesBefore;
            buckets[minutesFromChange] = new List<SensorGlucose>();
        }

        var beforeWindows = new List<List<SensorGlucose>>();
        var afterWindows = new List<List<SensorGlucose>>();

        var windowReadings = 0L;

        // For each site change, collect glucose readings into corresponding buckets
        foreach (var changeTime in siteChanges)
        {
            if (changeTime == 0)
                continue;

            var windowStart = changeTime - (minutesBefore * 60 * 1000); // Convert minutes to milliseconds
            var windowEnd = changeTime + (minutesAfter * 60 * 1000);

            var left = 0;
            var right = entriesList.Count;
            while (left < right)
            {
                var middle = left + (right - left) / 2;
                if (entriesList[middle].Mills < windowStart)
                    left = middle + 1;
                else
                    right = middle;
            }

            var afterEnd = SortedSearch.FirstWhere(entriesList, e => e.Mills > windowEnd);
            windowReadings += afterEnd - left;
            if (windowReadings > MaxSiteChangeReadings)
                throw new InputRefusedException(
                    "The times around the site changes hold too many readings. Use a shorter period, or fewer hours around a change.");

            var before = new List<SensorGlucose>();
            var after = new List<SensorGlucose>();

            for (var i = left; i < afterEnd; i++)
            {
                var entry = entriesList[i];
                var minutesFromChange = (entry.Mills - changeTime) / (60.0 * 1000.0);
                (minutesFromChange < 0 ? before : after).Add(entry.Entry);

                // Find the appropriate bucket
                var bucketMinutes =
                    ((int)Math.Floor(minutesFromChange / bucketSizeMinutes)) * bucketSizeMinutes;

                // Clamp to valid range
                if (bucketMinutes < -minutesBefore)
                    bucketMinutes = -minutesBefore;
                if (bucketMinutes >= minutesAfter)
                    bucketMinutes = minutesAfter - bucketSizeMinutes;

                if (buckets.ContainsKey(bucketMinutes))
                {
                    buckets[bucketMinutes].Add(entry.Entry);
                }
            }

            beforeWindows.Add(before);
            afterWindows.Add(after);
        }

        // Calculate statistics for each bucket
        var dataPoints = new List<SiteChangeImpactDataPoint>();
        var beforeValues = new List<double>();
        var afterValues = new List<double>();
        SensorRangeShare? ShareOfReadings(Func<int, bool> window)
        {
            var sides = buckets.Where(b => window(b.Key)).SelectMany(b => b.Value).Select(r => r.OutsideSensorRange).ToList();
            return SensorRangeShare.Of(sides.Count(s => s is SensorRangeSide.Below), sides.Count(s => s is SensorRangeSide.Above), sides.Count);
        }

        foreach (var kvp in buckets.OrderBy(b => b.Key))
        {
            var minutesFromChange = kvp.Key;
            var values = kvp.Value.Select(r => r.Mgdl).ToList();

            if (values.Count == 0)
                continue;

            var sorted = GlucoseStatistics.Ascending(values);
            var mean = values.Average();
            var stdDev = GlucoseStatistics.StandardDeviation(values, mean);

            dataPoints.Add(
                new SiteChangeImpactDataPoint
                {
                    MinutesFromChange = minutesFromChange,
                    AverageGlucose = ScaledRounding.Round(mean, 1),
                    MedianGlucose = ScaledRounding.Round(CalculatePercentile(sorted, 50), 1),
                    StdDev = ScaledRounding.Round(stdDev, 1),
                    Count = values.Count,
                    Percentile10 = ScaledRounding.Round(CalculatePercentile(sorted, 10), 1),
                    Percentile25 = ScaledRounding.Round(CalculatePercentile(sorted, 25), 1),
                    Percentile75 = ScaledRounding.Round(CalculatePercentile(sorted, 75), 1),
                    Percentile90 = ScaledRounding.Round(CalculatePercentile(sorted, 90), 1),
                    OutsideSensorRange = GlucoseStatistics.PercentileSides(kvp.Value.Select(r => (r.Mgdl, r.OutsideSensorRange))),
                }
            );

            // Collect values for before/after summary
            if (minutesFromChange < 0)
            {
                beforeValues.AddRange(values);
            }
            else
            {
                afterValues.AddRange(values);
            }
        }

        result.DataPoints = dataPoints;
        result.HasSufficientData =
            dataPoints.Count >= 10 && beforeValues.Count >= 50 && afterValues.Count >= 50;

        // Calculate summary statistics
        if (beforeValues.Count > 0 && afterValues.Count > 0)
        {
            var avgBefore = beforeValues.Average();
            var avgAfter = afterValues.Average();

            var tirBefore = TargetPercentOverWindows(beforeWindows);
            var tirAfter = TargetPercentOverWindows(afterWindows);

            // Calculate CV (coefficient of variation)
            var stdDevBefore = GlucoseStatistics.StandardDeviation(beforeValues, avgBefore);
            var stdDevAfter = GlucoseStatistics.StandardDeviation(afterValues, avgAfter);
            var cvBefore = avgBefore > 0 ? (stdDevBefore / avgBefore) * 100 : 0;
            var cvAfter = avgAfter > 0 ? (stdDevAfter / avgAfter) * 100 : 0;

            result.Summary = new SiteChangeImpactSummary
            {
                AvgGlucoseBeforeChange = ScaledRounding.Round(avgBefore, 1),
                AvgGlucoseAfterChange = ScaledRounding.Round(avgAfter, 1),
                BeforeOutsideSensorRange = ShareOfReadings(minute => minute < 0),
                AfterOutsideSensorRange = ShareOfReadings(minute => minute >= 0),
                TimeInRangeBeforeChange = ScaledRounding.Round(tirBefore, 1),
                TimeInRangeAfterChange = ScaledRounding.Round(tirAfter, 1),
                CvBeforeChange = ScaledRounding.Round(cvBefore, 1),
                CvAfterChange = ScaledRounding.Round(cvAfter, 1),
            };
        }

        return result;
    }

    /// <summary>
    /// Percentage of the minutes <paramref name="windows"/> cover that are in the target range.
    /// Each window is its own series, so the stretch between one site change's window and the next
    /// is credited to neither.
    /// </summary>
    private double TargetPercentOverWindows(IEnumerable<List<SensorGlucose>> windows)
    {
        double targetMinutes = 0, coveredMinutes = 0;
        foreach (var window in windows)
        {
            var (metrics, covered) = TimeInRangeOverCoverage(window);
            targetMinutes += metrics.Durations.Target;
            coveredMinutes += covered;
        }

        return GlucoseCadence.PercentOfCovered(targetMinutes, coveredMinutes);
    }

    #endregion
}
