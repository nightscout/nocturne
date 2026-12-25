using Nocturne.Connectors.Core.Models;

namespace Nocturne.Connectors.Tidepool.Configurations;

public static class TidepoolConstants
{
    /// <summary>
    ///     How far back a scheduled run reads the treatments and the finger-stick readings once per
    ///     <see cref="LookBackInterval"/>. A pump uploaded later than this, behind a newer record from another
    ///     device, needs a sync of that range.
    /// </summary>
    public static readonly TimeSpan LookBack = TimeSpan.FromDays(30);

    /// <summary>
    ///     How often a scheduled run reads the whole <see cref="LookBack"/>, and so how long a record behind a
    ///     newer one can wait after its upload.
    /// </summary>
    public static readonly TimeSpan LookBackInterval = TimeSpan.FromHours(3);

    /// <summary>
    ///     How far back every scheduled run reads the treatments at least, so that a record corrected soon after it was
    ///     read, such as a bolus that is stopped, does not wait for the look-back.
    /// </summary>
    public static readonly TimeSpan CorrectionWindow = TimeSpan.FromHours(6);

    /// <summary>How long after a look-back read that failed the next one is made.</summary>
    public static readonly TimeSpan LookBackRetryInterval = TimeSpan.FromHours(1);

    /// <summary>The resume-state key the last look-back read of <paramref name="type"/> that succeeded is kept under.</summary>
    public static string LookBackReadStamp(SyncDataType type) => $"lookback-read:{type}";

    /// <summary>The resume-state key the last look-back read of <paramref name="type"/> that was started is kept under.</summary>
    public static string LookBackAttemptStamp(SyncDataType type) => $"lookback-attempt:{type}";

    public static class Servers
    {
        public const string Us = "api.tidepool.org";
        public const string Development = "dev-api.tidepool.org";
    }

    public static class Headers
    {
        public const string SessionToken = "x-tidepool-session-token";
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
