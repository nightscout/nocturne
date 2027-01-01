namespace Nocturne.Infrastructure.Apns;

/// <summary>One push for Apple's push service (APNs). The caller sets everything Apple asks for.</summary>
public sealed record ApnsPush
{
    public required ApnsKey Key { get; init; }

    /// <summary>One of <see cref="ApnsEnvironment"/>, exactly. Any other value is refused.</summary>
    public required string Environment { get; init; }

    /// <summary>The push token that Apple gave the app, in hexadecimal digits.</summary>
    public required string Token { get; init; }

    /// <summary>The bundle id of the app, with the suffix that Apple wants for some push types.</summary>
    public required string Topic { get; init; }

    /// <summary>
    /// Apple's name of the type, such as <c>alert</c>, <c>background</c>, <c>liveactivity</c> or
    /// <c>widgets</c>. It is text so that a type Apple adds needs no change here.
    /// </summary>
    public required string PushType { get; init; }

    public required ApnsPriority Priority { get; init; }

    /// <summary>The JSON body, sent as it is.</summary>
    public required string Payload { get; init; }

    /// <summary>
    /// When Apple stops trying to deliver. Null leaves it to Apple, and <see cref="DateTimeOffset.UnixEpoch"/>
    /// asks for one try without storing the push.
    /// </summary>
    public DateTimeOffset? Expiration { get; init; }

    /// <summary>
    /// Pushes with the same id show as one notification. Set it wherever the same push shown twice is a
    /// problem (<see cref="ApnsClient"/>). Apple allows 64 bytes.
    /// </summary>
    public string? CollapseId { get; init; }

    /// <summary>Whether a push without an answer is not sent a second time, for one that must not come twice.</summary>
    public bool SendsOnce { get; init; }

    /// <summary>Leaves out the push token, the key and the body, since a log line writes this text.</summary>
    public override string ToString() => $"APNs {PushType} push, {Environment}, topic {Topic}, {Key}";
}

/// <summary>Apple's two push services. A push token and a key can belong to one of them only.</summary>
public static class ApnsEnvironment
{
    public const string Production = "production";
    public const string Sandbox = "sandbox";
}

public enum ApnsPriority
{
    /// <summary>The device's power comes before everything else, and the push does not wake it.</summary>
    Low = 1,

    /// <summary>Delivered with the device's power in mind. A <c>background</c> push must have it.</summary>
    Normal = 5,

    /// <summary>Delivered at once.</summary>
    Immediate = 10,
}

/// <summary>A key from an Apple developer account that signs pushes for its team.</summary>
/// <param name="teamId">The ten characters of the team.</param>
/// <param name="keyId">The ten characters of the key.</param>
/// <param name="privateKey">The content of Apple's <c>.p8</c> file, or the PKCS #8 bytes that are in it.</param>
public sealed class ApnsKey(string teamId, string keyId, ReadOnlyMemory<byte> privateKey)
{
    public string TeamId { get; } = teamId;

    public string KeyId { get; } = keyId;

    internal ReadOnlyMemory<byte> PrivateKey { get; } = privateKey;

    /// <summary>
    /// Whether this is a key that signs pushes, so that a service can say at its start what it would else say with
    /// each push (<see cref="ApnsOutcome.UnreadableKey"/>). Whether Apple knows the key shows only when it is used.
    /// </summary>
    public bool CanSign() => ProviderTokens.CanRead(PrivateKey.Span);

    public override string ToString() => $"team {TeamId}, key {KeyId}";
}
