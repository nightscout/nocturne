using System.Collections.Frozen;

namespace Nocturne.Connectors.Dexcom.Configurations;

/// <summary>
///     Constants specific to Dexcom Share connector
/// </summary>
public static class DexcomConstants
{
    /// <summary>How far back a scheduled run reads once per <see cref="LookBackInterval"/>: all that Dexcom Share keeps.</summary>
    public static readonly TimeSpan LookBack = TimeSpan.FromHours(24);

    /// <summary>
    ///     How often a scheduled run reads the whole <see cref="LookBack"/>, and so how long a reading behind a newer one
    ///     can wait after its upload.
    /// </summary>
    public static readonly TimeSpan LookBackInterval = TimeSpan.FromHours(1);

    /// <summary>
    ///     How near a stored reading one of the look-back is left out: under half the sensor's 5 minutes, so a single
    ///     missing reading is still stored.
    /// </summary>
    public static readonly TimeSpan SameReadingWindow = TimeSpan.FromMinutes(2);

    /// <summary>The resume-state key of when the last look-back was started.</summary>
    public const string LookBackStamp = "lookback";

    /// <summary>
    ///     Known Dexcom Share servers
    /// </summary>
    public static class Servers
    {
        public const string Us = "share2.dexcom.com";
        public const string Ous = "shareous1.dexcom.com";
    }

    /// <summary>
    ///     Dexcom Share reports a refused credential as HTTP 500 carrying one of these in the
    ///     <c>Code</c> field, so the status alone reads as a server fault worth retrying. Repeating
    ///     the request is what earns <c>SSO_AuthenticateMaxAttemptsExceeded</c>.
    /// </summary>
    public static readonly FrozenSet<string> RejectedCredentialCodes = new[]
    {
        "AccountPasswordInvalid",
        "SSO_AuthenticateAccountNotFound",
        "SSO_AuthenticatePasswordInvalid",
        AccountLockedCode,
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The property of a failed answer that names the failure by its code.</summary>
    public const string ErrorCodeProperty = "Code";

    /// <summary>
    ///     What Dexcom Share says of a session it no longer honours. Like
    ///     <see cref="RejectedCredentialCodes"/> they arrive as HTTP 500, so the status alone does not
    ///     tell an ended session from a server fault.
    /// </summary>
    public static readonly FrozenSet<string> EndedSessionCodes = new[]
    {
        "SessionNotValid",
        "SessionIdNotFound",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The <see cref="RejectedCredentialCodes"/> member that says the account is locked.</summary>
    public const string AccountLockedCode = "SSO_AuthenticateMaxAttemptsExceeded";
}