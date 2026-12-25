namespace Nocturne.Core.Constants;

/// <summary>
/// Glucose unit conversion constants shared by models, connectors, analytics, and widgets.
/// </summary>
public static class GlucoseConstants
{
    /// <summary>
    /// Milligrams per decilitre in one millimole per litre of glucose: the conventional CGM-ecosystem
    /// factor, about 1 part in 7,000 above the 180.156 g/mol molar mass divided by 10.
    /// </summary>
    public const double MgdlPerMmol = 18.0182;

    /// <summary>
    /// <see cref="MgdlPerMmol"/> for decimal arithmetic. A cast of the double is a different number.
    /// </summary>
    public const decimal MgdlPerMmolDecimal = 18.0182m;

    /// <summary>
    /// Bottom of the consensus in-range band in mg/dL — the boundary time-in-range is measured
    /// against and below which a reading is drawn as low, before any tenant threshold overrides it.
    /// Not the legacy Nightscout <c>bgTargetBottom</c> alarm setting, which ships 80; that one is
    /// <see cref="ApplicationConstants.Web.Thresholds.BgTargetBottom"/>.
    /// </summary>
    public const double TargetBottomMgdl = 70;

    /// <summary>
    /// Top of the consensus in-range band in mg/dL. See <see cref="TargetBottomMgdl"/>.
    /// </summary>
    public const double TargetTopMgdl = 180;

    /// <summary>
    /// Top of the tight target band in mg/dL, which shares its bottom with
    /// <see cref="TargetBottomMgdl"/>.
    /// </summary>
    public const double TightTargetTopMgdl = 140;

    /// <summary>
    /// Clinically significant hypoglycaemia in mg/dL: the level-2 boundary the consensus reports
    /// time below, distinct from the level-1 boundary at <see cref="TargetBottomMgdl"/>.
    /// </summary>
    public const double VeryLowMgdl = 54;

    /// <summary>
    /// Clinically significant hyperglycaemia in mg/dL. See <see cref="VeryLowMgdl"/>.
    /// </summary>
    public const double VeryHighMgdl = 250;

    /// <summary>
    /// The rate of change in mg/dL per minute, either way, beyond which CGM clients show a double arrow: glucose rising or
    /// falling fast. Each arrow edge is strict, as Dexcom and Trio draw them: a rate of exactly 3 is a single arrow.
    /// </summary>
    public const decimal DoubleArrowMgdlPerMinute = 3.0m;

    /// <summary>
    /// The rate of change in mg/dL per minute, either way, beyond which CGM clients show a single arrow rather than an
    /// angled one. See <see cref="DoubleArrowMgdlPerMinute"/>.
    /// </summary>
    public const decimal SingleArrowMgdlPerMinute = 2.0m;

    /// <summary>
    /// The rate of change in mg/dL per minute, either way, beyond which CGM clients show an angled arrow rather than a flat
    /// one. See <see cref="DoubleArrowMgdlPerMinute"/>.
    /// </summary>
    public const decimal AngledArrowMgdlPerMinute = 1.0m;

    /// <summary>
    /// How old, in minutes, a glucose reading may be and still be shown as current; one older than this is stale.
    /// The rule Trio applies to its loop input, its glucose alerts and its home screen: it allows for one missed
    /// transmission of a sensor that reports every 5 minutes.
    /// </summary>
    public const int StaleAfterMinutes = 12;

    /// <summary>
    /// Exclusive ceiling in mg/dL for a value to count as a glucose reading in the statistics:
    /// above anything a CGM reports as a number, so a larger value is a sentinel or a unit error.
    /// </summary>
    public const double MaxPlausibleMgdl = 600;

    /// <summary>
    /// Estimated A1c in NGSP percent below which the report counts the target as met. A care team
    /// sets an individual target; this is the general one.
    /// </summary>
    public const double A1cTargetPercent = 7;

    /// <summary>
    /// Mean glucose in mg/dL below which the AGP report counts the goal as met: the mean whose GMI is
    /// <see cref="A1cTargetPercent"/>.
    /// </summary>
    public const double MeanGlucoseTargetMgdl = 154;

    /// <summary>
    /// <see cref="MeanGlucoseTargetMgdl"/> in mmol/L as AGP Report v5.0 prints it. Converting the
    /// mg/dL figure gives 8.5, so the printed one is kept as its own constant.
    /// </summary>
    public const double MeanGlucoseTargetMmol = 8.6;

    /// <summary>
    /// Coefficient of variation in percent at or below which glucose counts as stable.
    /// </summary>
    public const double CoefficientOfVariationTargetPercent = 36;

    /// <summary>
    /// Coefficient of variation in percent above which glucose counts as variable. Between this and
    /// <see cref="CoefficientOfVariationTargetPercent"/> it counts as moderate.
    /// </summary>
    public const double CoefficientOfVariationVariablePercent = 50;

    /// <summary>
    /// Tile fill per glucose status as <c>RRGGBB</c>, for the native surfaces that paint a reading
    /// directly — the desktop tray tile and the taskbar sparkline — instead of resolving the web
    /// theme's status tokens.
    /// </summary>
    public static class StatusPalette
    {
        /// <summary>Between <see cref="TargetBottomMgdl"/> and <see cref="TargetTopMgdl"/>.</summary>
        public const string InRange = "36C76A";

        /// <summary>Above <see cref="TargetTopMgdl"/>.</summary>
        public const string High = "E6B800";

        /// <summary>Below <see cref="TargetBottomMgdl"/>.</summary>
        public const string Low = "E0533D";
    }
}
