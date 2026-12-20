namespace Nocturne.Core.Models.V4;

/// <summary>A record that holds the identifier its data source gave it, the second half of its sync key.</summary>
public interface ISyncIdentified
{
    /// <summary>The identifier the record's <see cref="IV4Record.DataSource"/> gave it, if any.</summary>
    string? SyncIdentifier { get; set; }
}
