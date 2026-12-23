namespace Nocturne.Connectors.Tidepool.Configurations;

public static class TidepoolConstants
{
    /// <summary>
    ///     How far back a scheduled run reads the treatments once per <see cref="LookBackInterval"/>. A pump
    ///     uploaded later than this, behind a newer dose from another device, needs a sync of that range.
    /// </summary>
    public static readonly TimeSpan LookBack = TimeSpan.FromDays(30);

    /// <summary>
    ///     How often a scheduled run reads the whole <see cref="LookBack"/>, and so how long a dose behind a
    ///     newer one can wait after its upload.
    /// </summary>
    public static readonly TimeSpan LookBackInterval = TimeSpan.FromHours(3);

    /// <summary>How long after a look-back read that failed the next one is made.</summary>
    public static readonly TimeSpan LookBackRetryInterval = TimeSpan.FromHours(1);

    /// <summary>The resume-state key the last look-back read that succeeded is recorded under.</summary>
    public const string LookBackReadStamp = "lookback-read";

    /// <summary>The resume-state key the last look-back read that was started is recorded under.</summary>
    public const string LookBackAttemptStamp = "lookback-attempt";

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
        public const string PhysicalActivity = "physicalActivity";
        public const string PumpSettings = "pumpSettings";
    }
}
