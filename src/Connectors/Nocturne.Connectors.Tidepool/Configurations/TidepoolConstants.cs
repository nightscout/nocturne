using Nocturne.Connectors.Core.Models;

namespace Nocturne.Connectors.Tidepool.Configurations;

public static class TidepoolConstants
{
    /// <summary>
    ///     How far back a scheduled run reads the treatments and the finger-stick readings once per
    ///     <see cref="LookBackInterval"/>, and the sensor glucose once per <see cref="SensorLookBackInterval"/>.
    ///     A pump uploaded later than this, behind a newer record from another device, needs a sync of that range.
    /// </summary>
    public static readonly TimeSpan LookBack = TimeSpan.FromDays(30);

    /// <summary>
    ///     How often a scheduled run reads the treatments and the finger-stick readings of the whole
    ///     <see cref="LookBack"/>, and so how long one behind a newer record can wait after its upload.
    /// </summary>
    public static readonly TimeSpan LookBackInterval = TimeSpan.FromHours(3);

    /// <summary>
    ///     How far back every scheduled run reads the treatments at least, so that a record corrected soon after it was
    ///     read, such as a bolus that is stopped, does not wait for the look-back.
    /// </summary>
    public static readonly TimeSpan CorrectionWindow = TimeSpan.FromHours(6);

    /// <summary>How long after a look-back read that failed the next one is made.</summary>
    public static readonly TimeSpan LookBackRetryInterval = TimeSpan.FromHours(1);

    /// <summary>
    ///     How often a scheduled run reads the sensor glucose of the whole <see cref="LookBack"/>: about 8,600
    ///     readings in one answer for one sensor, so less often than <see cref="LookBackInterval"/>.
    /// </summary>
    public static readonly TimeSpan SensorLookBackInterval = TimeSpan.FromDays(1);

    /// <summary>
    ///     How near a stored reading, or one of another device, a sensor reading of the look-back is left out. Two
    ///     devices that follow one sensor send each of its values at slightly different times.
    /// </summary>
    public static readonly TimeSpan SameReadingWindow = TimeSpan.FromMinutes(5);

    /// <summary>The resume-state key the last look-back read of <paramref name="type"/> that succeeded is kept under.</summary>
    public static string LookBackReadStamp(SyncDataType type) => $"lookback-read:{type}";

    /// <summary>The resume-state key the last look-back read of <paramref name="type"/> that was started is kept under.</summary>
    public static string LookBackAttemptStamp(SyncDataType type) => $"lookback-attempt:{type}";

    /// <summary><see cref="LookBackReadStamp"/> of the sensor glucose.</summary>
    public const string SensorLookBackReadStamp = "lookback-read:sensor";

    /// <summary><see cref="LookBackAttemptStamp"/> of the sensor glucose.</summary>
    public const string SensorLookBackAttemptStamp = "lookback-attempt:sensor";

    /// <summary>The resume-state key of when every finger stick of the account was read (<c>SyncFingerSticksAsync</c>).</summary>
    public const string FingerStickHistoryReadStamp = "finger-stick-history-read";

    /// <summary>The resume-state key of when that read was last started.</summary>
    public const string FingerStickHistoryAttemptStamp = "finger-stick-history-attempt";

    public static class Servers
    {
        public const string Us = "api.tidepool.org";
        public const string Development = "dev-api.tidepool.org";
    }

    public static class Headers
    {
        public const string SessionToken = "x-tidepool-session-token";
    }

    /// <summary>How a <see cref="DataTypes.Smbg"/> record came about. A meter's own reading has none.</summary>
    public static class FingerStickSubTypes
    {
        /// <summary>A pump's copy of what a meter sent it.</summary>
        public const string Linked = "linked";

        /// <summary>A scan of a sensor.</summary>
        public const string Scanned = "scanned";
    }

    public static class DataTypes
    {
        public const string Cbg = "cbg";
        public const string Smbg = "smbg";
        public const string Bolus = "bolus";
        public const string Food = "food";

        /// <summary>A use of the bolus calculator of a pump, which holds the carbs an uploaded pump was given.</summary>
        public const string Wizard = "wizard";
        public const string PhysicalActivity = "physicalActivity";
        public const string PumpSettings = "pumpSettings";
    }
}
