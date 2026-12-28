using Nocturne.Connectors.Core.Extensions;

namespace Nocturne.Connectors.Core.Utilities;

/// <summary>
///     Builds the keys a connector stores its records under: its registered
///     <see cref="ConnectorRegistrationAttribute.LegacyIdPrefix"/>, then the vendor key parts the
///     connector chooses, joined by underscores. The repository skips a record whose key a stored
///     row already carries, so a key that changes stores every record again.
/// </summary>
/// <remarks>
///     Parts are formatted as string interpolation formats them, in the current culture. Only the
///     Glooko keys that carry a <see cref="double"/> depend on it, because the stored keys were built
///     that way. A caller adding a numeric or date part to any other key formats it invariantly first.
/// </remarks>
public readonly record struct ConnectorLegacyIds(string Prefix)
{
    /// <exception cref="InvalidOperationException">
    ///     <typeparamref name="TConfig"/> declares no registration, or one with neither a data source
    ///     id nor a legacy id prefix.
    /// </exception>
    public static ConnectorLegacyIds For<TConfig>() =>
        ConnectorRegistrationAttribute.DeclaredOn(typeof(TConfig)).LegacyIdPrefix is { Length: > 0 } prefix
            ? new ConnectorLegacyIds(prefix)
            : throw new InvalidOperationException(
                $"{typeof(TConfig).Name} declares no {nameof(ConnectorRegistrationAttribute.LegacyIdPrefix)}.");

    /// <param name="parts">
    ///     Vendor key parts, already formatted: a part is written as <c>ToString()</c> gives it in the
    ///     current culture.
    /// </param>
    public string Of(params object?[] parts) => $"{Prefix}_{string.Join('_', parts.Select(part => $"{part}"))}";

    /// <summary>The vendor id that <see cref="Of"/> built <paramref name="legacyId"/> with alone, or null for a key of another prefix.</summary>
    public string? SourceIdOf(string legacyId) =>
        legacyId.StartsWith($"{Prefix}_", StringComparison.Ordinal) ? legacyId[(Prefix.Length + 1)..] : null;

    /// <summary>
    ///     What follows <paramref name="kind"/> in a key <see cref="Of"/> built with it as the first part, or
    ///     null for any other key.
    /// </summary>
    public string? KeyAfter(string kind, string legacyId)
    {
        var lead = $"{Of(kind)}_";
        return legacyId.StartsWith(lead, StringComparison.Ordinal) ? legacyId[lead.Length..] : null;
    }

    /// <summary>
    ///     The prefix and a SHA-1 of <see cref="Of"/>, for a record the vendor gives no id of its own,
    ///     whose key is built from its time and content.
    /// </summary>
    /// <param name="parts">Formatted as <see cref="Of"/> formats them.</param>
    public string Hashed(params object?[] parts) => $"{Prefix}_{HashUtils.Sha1Hex(Of(parts))}";

    /// <summary>
    ///     The correlation id of the records a source record splits into. It follows from the record, so
    ///     every sync names the same group: a stored record that came under a new id each time would take
    ///     its group along each time, and what a person has open to add to the group would name one that is gone.
    /// </summary>
    /// <param name="parts">What names the source record, as <see cref="Of"/> takes it.</param>
    public Guid GroupOf(params object?[] parts) => HashUtils.StableGuid($"correlation:{Of(parts)}");
}
