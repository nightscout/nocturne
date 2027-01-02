namespace Nocturne.API.Models.Requests.V4;

/// <summary>
/// An update request that can name the fields its sender did not change. An update replaces the record, so a form that
/// was opened before another writer corrected a dose would otherwise write the old dose back with the time it changed.
/// </summary>
/// <seealso cref="Controllers.V4.Base.UnchangedFields"/>
public interface IStatesUnchanged
{
    /// <summary>The names of the request fields that keep what is stored now, whatever the request holds for them.</summary>
    IReadOnlyList<string>? Unchanged { get; }
}
