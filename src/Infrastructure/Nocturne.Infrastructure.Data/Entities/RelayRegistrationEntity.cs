using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// This instance's registration with Nocturne Relay: its key, the relay's id for it, a connect that
/// waits for approval, the last entitlement token the relay signed, and which process holds the
/// socket. Platform-level, and one row at most (<see cref="SingletonId"/>).
/// </summary>
/// <remarks>
/// The private keys are Data Protection payloads for the reason
/// <c>PeerSigningKeyStore</c> gives: the key ring does not derive from the instance key.
/// </remarks>
[Table("relay_registration")]
public class RelayRegistrationEntity : ISystemTimestamped
{
    public static readonly Guid SingletonId = Guid.Parse("00000000-0000-7000-8000-00000000e1a7");

    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    /// <summary>The relay's id for this instance. Null until the first connect is approved.</summary>
    [MaxLength(128)]
    [Column("instance_id")]
    public string? InstanceId { get; set; }

    /// <summary>The public JWK of the key the relay holds for this instance.</summary>
    [Column("public_jwk")]
    public string? PublicJwk { get; set; }

    /// <summary>The PKCS#8 private key of <see cref="PublicJwk"/>, as a Data Protection payload.</summary>
    [Column("protected_private_key")]
    public byte[]? ProtectedPrivateKey { get; set; }

    [Column("connected_at")]
    public DateTime? ConnectedAt { get; set; }

    /// <summary>
    /// The public origin of the apex the relay registered this instance by, which its sign-in broker
    /// sends people back to. Null for a registration approved before it was stored.
    /// </summary>
    [MaxLength(512)]
    [Column("origin")]
    public string? Origin { get; set; }

    /// <summary>The origin a connect that waits for approval registers (<see cref="Origin"/>).</summary>
    [MaxLength(512)]
    [Column("pending_origin")]
    public string? PendingOrigin { get; set; }

    /// <summary>The key a connect that waits for approval will swap in.</summary>
    [Column("pending_public_jwk")]
    public string? PendingPublicJwk { get; set; }

    [Column("pending_protected_private_key")]
    public byte[]? PendingProtectedPrivateKey { get; set; }

    /// <summary>
    /// The RFC 8628 device code. The relay redeems it only with a proof from the pending key, so it
    /// is worth nothing without that key.
    /// </summary>
    [MaxLength(512)]
    [Column("pending_device_code")]
    public string? PendingDeviceCode { get; set; }

    [MaxLength(64)]
    [Column("pending_user_code")]
    public string? PendingUserCode { get; set; }

    [MaxLength(2048)]
    [Column("pending_verification_uri")]
    public string? PendingVerificationUri { get; set; }

    [MaxLength(2048)]
    [Column("pending_verification_uri_complete")]
    public string? PendingVerificationUriComplete { get; set; }

    [Column("pending_expires_at")]
    public DateTime? PendingExpiresAt { get; set; }

    /// <summary>Seconds between polls of the token endpoint, raised by each <c>slow_down</c>.</summary>
    [Column("pending_interval_seconds")]
    public int? PendingIntervalSeconds { get; set; }

    [Column("pending_next_poll_at")]
    public DateTime? PendingNextPollAt { get; set; }

    /// <summary>The last entitlement token that passed every check, kept so a restart acts on it.</summary>
    [Column("entitlement_token")]
    public string? EntitlementToken { get; set; }

    [Column("entitlement_fetched_at")]
    public DateTime? EntitlementFetchedAt { get; set; }

    /// <summary>
    /// Why the last connect or the registration stopped, as a code the UI words: the relay's error
    /// code, or one of this instance's.
    /// </summary>
    [MaxLength(64)]
    [Column("last_error")]
    public string? LastError { get; set; }

    /// <summary>The process that holds the socket, so replicas do not push each other off the relay.</summary>
    [Column("socket_holder")]
    public Guid? SocketHolder { get; set; }

    [Column("socket_lease_expires_at")]
    public DateTime? SocketLeaseExpiresAt { get; set; }

    /// <summary>
    /// Whether the holder's socket was open when it last renewed the lease. The socket columns are
    /// the holder's report, so every replica judges the relay's health from the same facts.
    /// </summary>
    [Column("socket_open")]
    public bool SocketOpen { get; set; }

    /// <summary>When the holder's socket last opened or closed, or the holder started without one.</summary>
    [Column("socket_changed_at")]
    public DateTime? SocketChangedAt { get; set; }

    /// <summary>When the relay last answered a heartbeat.</summary>
    [Column("socket_heartbeat_at")]
    public DateTime? SocketHeartbeatAt { get; set; }

    /// <summary>The relay's status of each transport from its last <c>pong</c>, as JSON.</summary>
    [Column("socket_transports", TypeName = "jsonb")]
    public string? SocketTransports { get; set; }

    /// <summary>
    /// Sends the relay failed in a row through its own fault, reset by one that arrived and by a
    /// socket that opened again.
    /// </summary>
    [Column("send_failures")]
    public int SendFailures { get; set; }

    /// <summary>When the last of <see cref="SendFailures"/> failed.</summary>
    [Column("send_failed_at")]
    public DateTime? SendFailedAt { get; set; }

    /// <summary>
    /// The chat platforms the bot reaches through the relay, by name,
    /// from its latest heartbeat, sorted and comma separated; null until the bot has reported since
    /// the server connected.
    /// </summary>
    [Column("relay_platforms")]
    [MaxLength(200)]
    public string? RelayPlatforms { get; set; }

    /// <summary>
    /// When the relay last stopped delivering, while it still does not; null while it delivers. The
    /// replica that sets or clears it sends the message that the relay stopped or came back.
    /// </summary>
    [Column("outage_since")]
    public DateTime? OutageSince { get; set; }

    /// <summary>The relay's shared Discord application, from the open socket's hello; null when it offers no Discord.</summary>
    [Column("discord_application_id")]
    [MaxLength(20)]
    public string? DiscordApplicationId { get; set; }

    /// <summary>The code a person types as <c>/connect</c> in Discord to reach this instance, from the hello.</summary>
    [Column("discord_connect_code")]
    [MaxLength(32)]
    public string? DiscordConnectCode { get; set; }

    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }
}
