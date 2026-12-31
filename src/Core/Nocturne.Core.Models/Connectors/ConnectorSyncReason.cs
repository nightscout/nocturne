using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Connectors;

/// <summary>
/// Why a connector did not sync, or a sync failed. The web app turns each value into its own text, so
/// no sync result or connector health carries English that a person reads.
/// </summary>
/// <remarks>
/// A member that starts with <c>GoogleHealth</c> is a Google Health import code, named for its snake
/// case code (<c>rate_limited</c> is <c>GoogleHealthRateLimited</c>). One that starts with <c>Glooko</c> is
/// recorded by the Glooko connector alone, so its text can name Glooko; the same holds for
/// <c>Eversense</c>, <c>Twiist</c>, <c>MyLife</c> and <c>Tandem</c>.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<ConnectorSyncReason>))]
public enum ConnectorSyncReason
{
    /// <summary>A sync failed and nothing names the cause.</summary>
    Failed,

    /// <summary>The person turned the connector off.</summary>
    TurnedOff,

    /// <summary>The connector has no stored settings, or lacks a required one.</summary>
    NotSetUp,

    /// <summary>
    /// The site names an address of its own and stores no secret for it. The secret the instance's settings
    /// hold goes only to the address they name.
    /// </summary>
    OwnAddressNeedsOwnSecret,

    /// <summary>
    /// The site lacks a required setting that the instance's settings hold. They are for the only site of a server,
    /// and this one has several.
    /// </summary>
    ServerSettingsForOneSite,

    /// <summary>The stored settings failed to load.</summary>
    UnreadableSettings,

    /// <summary>A stored address does not decrypt under the instance key.</summary>
    UnreadableAddress,

    /// <summary>A setting holds a character that cannot go in a request header.</summary>
    SettingsNotSendable,

    /// <summary>A sign-in failed, with no word on why.</summary>
    /// <remarks>
    /// Nothing records it: a sign-in failure names one of the <c>SignIn</c> members below. It stays
    /// so a health row that holds it still reads back.
    /// </remarks>
    SignInFailed,

    /// <summary>
    /// The source refused the user name or password: it answered 401 or 403, or a body its provider
    /// reads as a refusal.
    /// </summary>
    SignInCredentialsRefused,

    /// <summary>The source refused the API secret or token that a sign-in sends in place of a password.</summary>
    SignInSecretRefused,

    /// <summary>The source said the account is locked after too many refused sign-ins.</summary>
    SignInAccountLocked,

    /// <summary>
    /// The saved sign-in expired or was revoked, and nothing saved can replace it, so only the person
    /// can, by connecting again.
    /// </summary>
    SignInReconnectRequired,

    /// <summary>
    /// The source accepted the credentials but asks the person to act on its own app or site first,
    /// such as accepting new terms or setting a new password.
    /// </summary>
    SignInAccountActionRequired,

    /// <summary>
    /// The source did not sign the account in on the configured server, and names another server for it.
    /// </summary>
    SignInWrongServer,

    /// <summary>
    /// The source or something in front of it refused the request for a reason other than the
    /// credentials, such as a firewall or an IP rule.
    /// </summary>
    SignInBlocked,

    /// <summary>Nothing at the configured address answered as the source.</summary>
    SignInWrongAddress,

    /// <summary>The saved account the source signed in to cannot be used, and only setting the connector up again replaces it.</summary>
    SignInSavedAccountUnusable,

    /// <summary>
    /// The source could not be signed in to. Says nothing about the credentials, so its text never
    /// sends a person to their password.
    /// </summary>
    SignInUnavailable,

    /// <summary>A fetch from the source failed and nothing names the cause.</summary>
    FetchFailed,

    /// <summary>
    /// The source refused a request for data with 401 or 403. Says nothing about the stored credentials:
    /// the session can have ended early, or the account cannot see the data.
    /// </summary>
    AccessRefused,

    /// <summary>The source refused a request because it had too many of them.</summary>
    RateLimited,

    /// <summary>No answer came from the source: its name did not resolve, the connection failed, or it took too long.</summary>
    SourceUnreachable,

    /// <summary>The source answered that it has a fault of its own.</summary>
    SourceUnavailable,

    /// <summary>The source answered with something the connector cannot read.</summary>
    AnswerUnreadable,

    /// <summary>Storing the fetched records failed.</summary>
    PublishFailed,

    /// <summary>The outbound guard refused a request, so it was never sent.</summary>
    RequestRefused,

    /// <summary>
    /// The address is on the server's own network, the server has several sites, and no platform
    /// administrator saved the address.
    /// </summary>
    PrivateAddressNotAllowed,

    /// <summary>The sync ran longer than its limit.</summary>
    TimedOut,

    /// <summary>The sync finished but the connector stored no new reading for too long.</summary>
    Stalled,

    /// <summary>Another sync of the connector is running.</summary>
    AlreadyRunning,

    /// <summary>The connector is not installed or is switched off for the instance.</summary>
    ConnectorUnavailable,

    /// <summary>The requested date range is not valid.</summary>
    InvalidRange,

    /// <summary>
    /// A re-import corrected the stored records it read, but it stopped before it reached all of them.
    /// </summary>
    ReimportCutShort,

    /// <summary>A sync stored the records it read, but it stopped before it had read its whole range.</summary>
    SyncCutShort,

    /// <summary>
    /// The account can see several people and the settings name none of them, or name more than one, so nothing is
    /// stored.
    /// </summary>
    PatientNotChosen,

    /// <summary>The settings name a person whose data the account cannot see, so nothing is stored.</summary>
    PatientNotFound,

    /// <summary>
    /// The settings name nobody, and the one person the account lists is not the one whose data the site holds
    /// (<see cref="FollowedPerson"/>), so nothing is stored.
    /// </summary>
    OtherPersonListed,

    /// <summary>New insulin is not stored, because the stored insulin could not all be moved to the correct time zone.</summary>
    GlookoInsulinHeld,

    /// <summary>The list of time zones the connector keeps for the account does not read, so nothing is stored.</summary>
    GlookoTimeZonesUnreadable,

    /// <summary>Glooko refused the account profile, and nothing else names the time zone of the account.</summary>
    GlookoTimeZoneUnknown,

    /// <summary>CGM readings were left out, because neither the account nor the readings name one glucose unit.</summary>
    GlookoGlucoseUnitUnknown,

    /// <summary>
    /// The sensitivities and targets of the newest pump settings were left out: Glooko named no glucose unit, or they
    /// are impossible in the one it named.
    /// </summary>
    GlookoSettingsUnitUnknown,

    /// <summary>
    /// The account signed in, but Glooko names another person as its current patient, so nothing is stored.
    /// </summary>
    GlookoOtherPatient,

    /// <summary>
    /// Glooko accepted the credentials but asks for a two-factor code, which the connector cannot give.
    /// </summary>
    GlookoTwoFactorRequired,

    /// <summary>The account signed in, but follows nobody in Eversense NOW, so there is no one to read.</summary>
    EversenseFollowsNobody,

    /// <summary>The account follows several people, and no patient username is set.</summary>
    EversenseFollowsSeveral,

    /// <summary>The account signed in, but no pump is registered to it.</summary>
    TandemNoPump,

    /// <summary>The account has pumps, and the configured serial number is of none of them.</summary>
    TandemPumpUnknown,

    /// <summary>The account signed in, but nobody shares data with it.</summary>
    TwiistFollowsNobody,

    /// <summary>The account follows several people, and the web app offers no way to name one.</summary>
    TwiistFollowsSeveral,

    /// <summary>The account sees several people and no patient ID is set, or the one set does not name one of them.</summary>
    MyLifePatientUnknown,

    /// <summary>
    /// More stored records are missing from the remote Nocturne instance than one comparison deletes, so none was.
    /// </summary>
    RemoteDeletesHeld,

    GoogleHealthNotConnected,
    GoogleHealthNoClient,
    GoogleHealthClientChanged,
    GoogleHealthInvalidCallback,
    GoogleHealthInvalidClientCredentials,
    GoogleHealthOauthScopeConfiguration,
    GoogleHealthOauthRequestInvalid,
    GoogleHealthInvalidTokenResponse,
    GoogleHealthAccountMismatch,
    GoogleHealthExpiredSignin,
    GoogleHealthOfflineAccessRequired,
    GoogleHealthPartialConsent,
    GoogleHealthPermissionDenied,
    GoogleHealthReconnectRequired,
    GoogleHealthRateLimited,
    GoogleHealthGoogleUnavailable,
    GoogleHealthAccountNotLinked,
    GoogleHealthInvalidGoogleRequest,
    GoogleHealthPreviewAccessDenied,
    GoogleHealthGoogleResourceNotFound,
    GoogleHealthDataAccessDenied,
    GoogleHealthInvalidTimeRange,
    GoogleHealthInvalidFilterOperator,
    GoogleHealthInvalidGoogleFilter,
    GoogleHealthInvalidGoogleDataType,
    GoogleHealthInvalidSourceFamily,
    GoogleHealthInvalidGoogleResponse,
    GoogleHealthUnsupportedType,
    GoogleHealthRevokeInGoogle,
    GoogleHealthHistoryTooLarge,
    GoogleHealthInvalidGoogleData,
    GoogleHealthPaginationFailed,
    GoogleHealthInternalSync,
    GoogleHealthInternalSyncNativeWrite,
    GoogleHealthActivationFailed,
}
