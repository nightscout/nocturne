namespace Nocturne.Core.Models.V4;

/// <summary>
/// Marks the models of treatments that a stored sync key names, not every record that has a <c>SyncIdentifier</c>. In
/// the legacy treatment tables, a part added to a treatment may inherit the key of the others.
/// </summary>
public interface ISyncIdentified
{
    /// <summary>The identifier the record's <see cref="IV4Record.DataSource"/> gave it, if any.</summary>
    string? SyncIdentifier { get; set; }
}
