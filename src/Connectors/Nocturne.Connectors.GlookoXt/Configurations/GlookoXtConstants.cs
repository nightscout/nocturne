using Nocturne.Connectors.GlookoXt.Mappers;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Connectors.GlookoXt.Services;
namespace Nocturne.Connectors.GlookoXt.Configurations;

/// <summary>
///     Wire constants of the Glooko XT (formerly Diabnext) patient API, reconstructed from the
///     Android app. The REST endpoints only sign a patient in; every data exchange happens over
///     Socket.IO events against the same host.
/// </summary>
public static class GlookoXtConstants
{
    /// <summary>REST and Socket.IO share this host; the web front end at my.glookoxt.com rejects API calls.</summary>
    public const string ServerUrl = "https://srv.glookoxt.com";

    /// <summary>The connector client the Socket.IO session sends through.</summary>
    public const string RealtimeHttpClientName = "GlookoXtRealtime";

    /// <summary>
    ///     The app sends this header on every sign-in request; the server rejects a request
    ///     without it.
    /// </summary>
    public const string AbTokenHeader = "x-ab-token";

    public static class Endpoints
    {
        /// <summary>Step one of the sign-in: checks the password and emails a one-time code.</summary>
        public const string PatientLogin = "/api/users/patient-login/";

        /// <summary>Step two of the sign-in: trades the emailed code for a long-lived JWT.</summary>
        public const string CodeAuth = "/api/users/code-auth";
    }

    public static class Events
    {
        /// <summary>Read API: <c>{ start_time, end_time }</c> (ISO-8601 UTC) answers <c>{ collected_data: [...] }</c>.</summary>
        public const string GetCollectedData = "GET_COLLECTED_DATA";

        /// <summary>Device catalogue: <c>{ product_type }</c> answers <c>{ brands: [{ name, products: [{ id, name }] }] }</c>.</summary>
        public const string GetProducts = "GET_PRODUCTS";

        /// <summary>The signed-in patient's profile; only the glucose unit and zone are read from it.</summary>
        public const string GetUserData = "GET_USER_DATA";

        /// <summary>CSV export: <c>{ start_date, end_date }</c> (<c>yyyy-MM-dd</c>) answers <c>{ export: "<csv>" }</c>.</summary>
        public const string ExportRecords = "EXPORT_RECORDS";
    }

    /// <summary>
    ///     Records the patient logs by hand reach the server whenever they open the app, so a window
    ///     that ends at "now" misses the entry they typed a minute ago with a timestamp a minute
    ///     ahead of the server clock. A little slack past now costs nothing.
    /// </summary>
    public static readonly TimeSpan FutureSlack = TimeSpan.FromHours(1);

    /// <summary>The stored JWT is handed out until this close to its expiry, then the tenant is sent back to sign in.</summary>
    public const int TokenLifetimeBufferMinutes = 60;

    /// <summary>A token without an <c>exp</c> claim is re-read from the configuration this often.</summary>
    public static readonly TimeSpan UnknownExpiryLifetime = TimeSpan.FromHours(6);

    /// <summary>
    ///     A day of a pumping patient is a few hundred records; a week keeps each Socket.IO answer
    ///     comfortably small while a six-month backfill stays under thirty round trips.
    /// </summary>
    public static readonly TimeSpan FetchChunk = TimeSpan.FromDays(7);

    /// <summary>
    ///     How long one Socket.IO request, or the handshake, may wait. The handshake has been seen
    ///     to take twenty-odd seconds on a slow day; a minute keeps that from reading as a refusal.
    /// </summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     The export is one CSV line per record and a fortnight of a pumping patient is some
    ///     twenty thousand lines; longer and the answer grows past what one acknowledgement
    ///     should carry.
    /// </summary>
    public static readonly TimeSpan ExportChunk = TimeSpan.FromDays(14);

    /// <summary>The resume stamp of the last scheduled run that stored all it read.</summary>
    public const string ReadUpToStamp = "read-up-to";

    /// <summary>
    ///     How far below <see cref="ReadUpToStamp"/> a scheduled run reads. A pump reports its basal as rate changes, each in
    ///     force until the next, so the newest one stored gets its end only when it is read again beside its
    ///     successor; and a phone that was offline sends its records after newer ones are stored.
    /// </summary>
    public static readonly TimeSpan ResumeOverlap = TimeSpan.FromDays(1);

    /// <summary>
    ///     How far back one scheduled run a day reads, for records that reached Glooko XT later than
    ///     <see cref="ResumeOverlap"/>.
    /// </summary>
    public static readonly TimeSpan LateRecords = TimeSpan.FromDays(14);

    /// <summary>The resume stamp of the last run that read <see cref="LateRecords"/>.</summary>
    public const string LateRecordsReadStamp = "late-records-read";
}
