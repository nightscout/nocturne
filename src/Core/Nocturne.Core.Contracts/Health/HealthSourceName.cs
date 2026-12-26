using Nocturne.Core.Constants;

namespace Nocturne.Core.Contracts.Health;

/// <summary>
/// A source of steps or heart rate as <see cref="HealthSourceOrder"/>, the choice of a person and the API name it: the
/// data source of its records, and for records copied from another Nocturne instance also the source they have there, as
/// <c>nocturne-remote-connector/google-health-connector</c>. A copy of a source is told apart from the source itself, which
/// can send the same day to both instances.
/// </summary>
/// <param name="DataSource">The data source as stored, or null for the records that name none.</param>
/// <param name="Origin">The source on the instance the records were copied from, or null when it is not known or they are no copies.</param>
public readonly record struct HealthSourceName(string? DataSource, string? Origin)
{
    private const string CopyPrefix = DataSources.NocturneRemoteConnector + "/";

    /// <summary>Whether the records were copied from another Nocturne instance.</summary>
    public bool IsCopied => DataSource == DataSources.NocturneRemoteConnector;

    public static HealthSourceName Parse(string? name) =>
        name?.StartsWith(CopyPrefix, StringComparison.OrdinalIgnoreCase) == true
            ? new(DataSources.NocturneRemoteConnector, name[CopyPrefix.Length..])
            : new(name, null);

    public override string? ToString() => Origin is null ? DataSource : CopyPrefix + Origin;
}
