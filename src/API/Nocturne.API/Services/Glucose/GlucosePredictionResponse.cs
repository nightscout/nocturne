using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// Response containing glucose predictions.
/// </summary>
public class GlucosePredictionResponse
{
    /// <summary>Timestamp when predictions were calculated</summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>Current blood glucose (mg/dL); null when the caller cannot read glucose or the loop did not report it</summary>
    public double? CurrentBg { get; set; }

    /// <summary>Rate of glucose change (mg/dL per 5 min); null when the caller cannot read glucose or the loop did not report it</summary>
    public double? Delta { get; set; }

    /// <summary>Where glucose settles once the insulin on board has acted (mg/dL); the server-side oref run leaves carbs on board out of it. Null when there is no forecast, the caller cannot read glucose or the loop did not report it</summary>
    public double? EventualBg { get; set; }

    /// <summary>Current insulin on board (U); null when the caller cannot read treatments or the loop did not report it</summary>
    public double? Iob { get; set; }

    /// <summary>Current carbs on board (g); null when no carb ratio is set, the readings do not show how much was absorbed, the caller cannot read treatments or the loop did not report it</summary>
    public double? Cob { get; set; }

    /// <summary>
    /// True when the forecast cannot work out carbs on board (<see cref="Cob"/>) and a carb entry falls in the
    /// treatments it reads, so the curves do not count those carbs.
    /// </summary>
    public bool CarbsNotCounted { get; set; }

    /// <summary>
    /// True when a reading the forecast starts from was past what the sensor can measure, so the curves run from a
    /// stand-in and are only an estimate; false when the caller cannot read glucose.
    /// </summary>
    public bool IsEstimate { get; set; }

    /// <summary>Sensitivity ratio used (1.0 = normal)</summary>
    public double? SensitivityRatio { get; set; }

    /// <summary>Prediction interval in minutes</summary>
    public int IntervalMinutes { get; set; } = 5;

    /// <summary>Prediction curves with different scenarios</summary>
    public PredictionCurves Predictions { get; set; } = new();

    /// <summary>
    /// The algorithm that made the curves: the uploading loop's, or <see cref="AidAlgorithm.OpenAps"/>
    /// for the server-side oref run. Null when it is not known.
    /// </summary>
    public AidAlgorithm? Algorithm { get; set; }
}

/// <summary>
/// Different prediction curves for visualization.
/// </summary>
public class PredictionCurves
{
    /// <summary>Main prediction curve (mg/dL values at 5-min intervals)</summary>
    public List<double>? Default { get; set; }

    /// <summary>IOB-only prediction (ignoring COB)</summary>
    public List<double>? IobOnly { get; set; }

    /// <summary>UAM (Unannounced Meal) prediction</summary>
    public List<double>? Uam { get; set; }

    /// <summary>COB-based prediction</summary>
    public List<double>? Cob { get; set; }

    /// <summary>Zero-temp prediction (what happens if basal stops)</summary>
    public List<double>? ZeroTemp { get; set; }
}
