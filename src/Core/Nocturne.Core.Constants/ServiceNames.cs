namespace Nocturne.Core.Constants;

/// <summary>
/// Shared service, parameter, and configuration key names used across the Nocturne
/// solution. Only constants that are actually referenced live here -- when
/// adding a new entry, make sure something consumes it.
/// </summary>
/// <seealso cref="ApplicationConstants"/>
/// <seealso cref="DataSources"/>
public static class ServiceNames
{
    // ========================================================================
    // Core Aspire resource names
    // ========================================================================

    /// <summary>
    /// Aspire resource name for the Nocturne ASP.NET Core API project.
    /// </summary>
    public const string NocturneApi = "nocturne-api";

    /// <summary>
    /// Aspire resource name for the Nocturne SvelteKit web frontend.
    /// </summary>
    public const string NocturneWeb = "nocturne-web";

    // ========================================================================
    // Database
    // ========================================================================

    /// <summary>
    /// Aspire resource name for the PostgreSQL database server.
    /// </summary>
    /// <seealso cref="ApplicationConstants.Database"/>
    public const string PostgreSql = "nocturne-postgres";

    // ========================================================================
    // SignalR Hubs
    // ========================================================================

    /// <summary>
    /// Hub name for real-time CGM data and treatment updates via SignalR.
    /// </summary>
    public const string DataHub = "data";

    /// <summary>
    /// Hub name for alarm and notification delivery via SignalR.
    /// </summary>
    public const string NotificationHub = "notification";

    // ========================================================================
    // Connector resource names
    // ========================================================================

    /// <summary>
    /// Aspire resource name for the Dexcom Share connector service.
    /// </summary>
    /// <seealso cref="DataSources.DexcomConnector"/>
    public const string DexcomConnector = "dexcom-connector";

    /// <summary>
    /// Aspire resource name for the FreeStyle Libre (LibreLinkUp) connector service.
    /// </summary>
    /// <seealso cref="DataSources.LibreConnector"/>
    public const string LibreConnector = "freestyle-connector";

    /// <summary>
    /// Aspire resource name for the Glooko connector service.
    /// </summary>
    /// <seealso cref="DataSources.GlookoConnector"/>
    public const string GlookoConnector = "glooko-connector";

    /// <summary>
    /// Aspire resource name for the upstream Nightscout bridging connector service.
    /// </summary>
    /// <seealso cref="DataSources.NightscoutConnector"/>
    public const string NightscoutConnector = "nightscout-connector";

    /// <summary>
    /// Aspire resource name for the Gluroo Global Connect connector service.
    /// </summary>
    /// <seealso cref="DataSources.GlurooConnector"/>
    public const string GlurooConnector = "gluroo-connector";

    /// <summary>
    /// Aspire resource name for the MyFitnessPal connector service.
    /// </summary>
    /// <seealso cref="DataSources.MyFitnessPalConnector"/>
    public const string MyFitnessPalConnector = "myfitnesspal-connector";

    /// <summary>
    /// Aspire resource name for the Tidepool connector service.
    /// </summary>
    /// <seealso cref="DataSources.TidepoolConnector"/>
    public const string TidepoolConnector = "tidepool-connector";

    /// <summary>
    /// Aspire resource name for the Home Assistant connector service.
    /// </summary>
    /// <seealso cref="DataSources.HomeAssistantConnector"/>
    public const string HomeAssistantConnector = "home-assistant-connector";

    /// <summary>
    /// Aspire resource name for the Eversense Now connector service.
    /// </summary>
    /// <seealso cref="DataSources.EversenseConnector"/>
    public const string EversenseConnector = "eversense-connector";

    /// <summary>
    /// Aspire resource name for the NocturneRemote connector service.
    /// </summary>
    public const string NocturneRemoteConnector = "nocturne-remote-connector";

    /// <summary>
    /// Aspire resource name for the Twiist Insight follower connector service.
    /// </summary>
    /// <seealso cref="DataSources.TwiistConnector"/>
    public const string TwiistConnector = "twiist-connector";

    /// <summary>
    /// Aspire resource name for the Medtronic CareLink connector service.
    /// </summary>
    /// <seealso cref="DataSources.CareLinkConnector"/>
    public const string CareLinkConnector = "carelink-connector";

    public const string GoogleHealthConnector = "google-health-connector";

    /// <seealso cref="DataSources.OuraConnector"/>
    public const string OuraConnector = "oura-connector";

    /// <summary>
    /// Aspire resource name for the Tandem Source (t:connect) connector service,
    /// which imports t:slim X2 / Mobi pump data.
    /// </summary>
    /// <seealso cref="DataSources.TConnectSyncConnector"/>
    public const string TConnectSyncConnector = "tconnectsync-connector";

    /// <summary>
    /// Aspire parameter names resolved by the AppHost via <c>AddParameter</c> and
    /// by services reading <c>Parameters:&lt;name&gt;</c> from configuration.
    /// </summary>
    public static class Parameters
    {
        /// <summary>
        /// Parameter name for the PostgreSQL superuser username.
        /// </summary>
        public const string PostgresUsername = "postgres-username";

        /// <summary>
        /// Parameter name for the PostgreSQL superuser password.
        /// </summary>
        public const string PostgresPassword = "postgres-password";

        /// <summary>
        /// Parameter name for the <c>nocturne_migrator</c> role password used by EF Core migrations.
        /// </summary>
        public const string PostgresMigratorPassword = "postgres-migrator-password";

        /// <summary>
        /// Parameter name for the <c>nocturne_app</c> role password used by the runtime DbContext pool.
        /// </summary>
        public const string PostgresAppPassword = "postgres-app-password";

        /// <summary>
        /// Parameter name for the <c>nocturne_web</c> role password used by the SvelteKit bot framework.
        /// </summary>
        public const string PostgresWebPassword = "postgres-web-password";

        /// <summary>
        /// Parameter name for the shared instance key used to authenticate between API and web services.
        /// </summary>
        /// <seealso cref="ConfigKeys.InstanceKey"/>
        public const string InstanceKey = "instance-key";

        /// <summary>
        /// Parameter name for the secret that encrypts the Data Protection key ring.
        /// </summary>
        /// <seealso cref="ConfigKeys.DataProtectionKey"/>
        public const string DataProtectionKey = "data-protection-key";
    }

    /// <summary>
    /// HTTP header names used for service-to-service authentication.
    /// </summary>
    public static class Headers
    {
        /// <summary>
        /// Header carrying the SHA1 hash of the shared instance key.
        /// </summary>
        /// <seealso cref="ConfigKeys.InstanceKey"/>
        public const string InstanceKey = "X-Instance-Key";

        /// <summary>
        /// Header naming the trusted service that is presenting the instance key
        /// (e.g. <c>nocturne-web</c>, <c>nocturne-bridge</c>, <c>nocturne-billing</c>).
        /// The instance key only authenticates when this marker is present, so a
        /// bare key accidentally forwarded onto an end-user request cannot elevate
        /// that request to admin and bypass per-tenant public-access controls.
        /// </summary>
        public const string InstanceService = "X-Instance-Service";

        /// <summary>
        /// Header carrying the address of the end user a service call is being made on behalf of,
        /// for a caller (the SSR server) the API cannot see the browser behind.
        /// </summary>
        public const string ClientIp = "X-Nocturne-Client-Ip";

        /// <summary>
        /// Header carrying the HMAC-SHA256 of <see cref="ClientIp"/>, keyed on the shared instance
        /// key. Without it the address is ignored, since any caller can write the address header.
        /// </summary>
        public const string ClientIpSignature = "X-Nocturne-Client-Ip-Signature";

        /// <summary>Response header of a v3 read that covers the last 24 hours only.</summary>
        public const string HistoryClamped = "X-Nocturne-History-Clamped";
    }

    /// <summary>
    /// Docker volume names used by the Aspire AppHost for persistent storage.
    /// </summary>
    public static class Volumes
    {
        /// <summary>
        /// Named volume for PostgreSQL data persistence across container restarts.
        /// </summary>
        public const string PostgresData = "nocturne-postgres-data";
    }

    /// <summary>
    /// The handshake between the one-click images' first-boot setup page and the Compose bundle it
    /// configures.
    /// </summary>
    public static class SelfHost
    {
        /// <summary>Compose profile of the setup page, run once by the image's systemd unit.</summary>
        public const string SetupProfile = "setup";

        /// <summary>Compose profile of the DuckDNS updater, switched on through <c>COMPOSE_PROFILES</c>.</summary>
        public const string DuckDnsProfile = "duckdns";

        /// <summary>
        /// Written next to <c>.env</c> once the base domain is settled; the image's systemd unit
        /// starts the stack only when it exists.
        /// </summary>
        public const string CompletionMarker = ".setup-complete";
    }

    /// <summary>
    /// Configuration keys consumed by services at runtime. Add only when the value is
    /// referenced from at least one place.
    /// </summary>
    public static class ConfigKeys
    {
        /// <summary>
        /// Shared secret between the API and web service for instance-level authentication.
        /// </summary>
        /// <seealso cref="Parameters.InstanceKey"/>
        public const string InstanceKey = "INSTANCE_KEY";

        /// <summary>
        /// Secret that encrypts the Data Protection key ring. It is kept outside the database, so a
        /// database backup alone cannot read what the key ring protects.
        /// </summary>
        /// <seealso cref="Parameters.DataProtectionKey"/>
        public const string DataProtectionKey = "DATA_PROTECTION_KEY";

        /// <summary>
        /// How the server was installed, which each published bundle and the chart set for themselves.
        /// </summary>
        public const string InstallType = "NOCTURNE_INSTALL_TYPE";

        /// <summary>
        /// Site name reported by the legacy Nightscout <c>/status</c> endpoint.
        /// </summary>
        public const string NightscoutSiteName = "Nightscout:SiteName";

        /// <summary>
        /// Glucose display units configuration key ("mg/dl" or "mmol").
        /// </summary>
        public const string DisplayUnits = "Display:Units";

        /// <summary>
        /// Whether to show raw (unfiltered) blood glucose values.
        /// </summary>
        public const string DisplayShowRawBG = "Display:ShowRawBG";

        /// <summary>
        /// Custom title displayed in the web client header.
        /// </summary>
        public const string DisplayCustomTitle = "Display:CustomTitle";

        /// <summary>
        /// Visual theme name for the web client.
        /// </summary>
        public const string DisplayTheme = "Display:Theme";

        /// <summary>
        /// Comma-separated list of plugins to display in the web client.
        /// </summary>
        /// <seealso cref="ApplicationConstants.Plugins"/>
        public const string DisplayShowPlugins = "Display:ShowPlugins";

        /// <summary>
        /// Whether to show glucose forecast/prediction lines.
        /// </summary>
        public const string DisplayShowForecast = "Display:ShowForecast";

        /// <summary>
        /// Y-axis scaling mode for the glucose chart (e.g., "linear", "log").
        /// </summary>
        public const string DisplayScaleY = "Display:ScaleY";

        /// <summary>
        /// UI language code (ISO 639-1) for localization.
        /// </summary>
        public const string LocalizationLanguage = "Localization:Language";

        /// <summary>
        /// Comma-separated list of feature flags to enable.
        /// </summary>
        public const string FeaturesEnable = "Features:Enable";
    }

    /// <summary>
    /// Default values for non-secret parameters when the user has not
    /// supplied one in configuration.
    /// </summary>
    public static class Defaults
    {
        /// <summary>
        /// Default PostgreSQL database name.
        /// </summary>
        public const string PostgresDatabase = "nocturne";

        /// <summary>
        /// Default PostgreSQL bootstrap superuser name. Used only at first
        /// container init to create the runtime roles; the app never connects
        /// as this user.
        /// </summary>
        public const string PostgresUsername = "nocturne";
    }
}
