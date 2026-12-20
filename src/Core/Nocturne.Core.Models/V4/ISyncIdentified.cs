namespace Nocturne.Core.Models.V4;

/// <summary>
/// Marks the models of the legacy treatment tables whose stored sync key a part added to the same treatment may
/// inherit, not every record that has a <c>SyncIdentifier</c>.
/// </summary>
public interface ISyncIdentified
{
    /// <summary>The identifier the record's <see cref="IV4Record.DataSource"/> gave it, if any.</summary>
    string? SyncIdentifier { get; set; }
}
