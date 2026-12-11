namespace Nocturne.Core.Contracts.Connectors;

/// <summary>
/// A stored connector address whose ciphertext does not decrypt under the current instance key, as
/// after a key change: its configuration key, and the ciphertext as stored, which a save that leaves
/// the address out stores again unchanged so it reads again if the earlier key returns. The
/// ciphertext is never logged or sent to a client; <see cref="ToString"/> gives the key only.
/// </summary>
public sealed record UnreadableAddress(string Key, string Ciphertext)
{
    /// <inheritdoc />
    public override string ToString() => Key;
}
