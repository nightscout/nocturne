using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The case rule of the legacy ids of one table: <see cref="LegacyIdCase"/> for a record table, and for a
/// profile table, whose keys are <c>"{documentId}:{store}"</c>, its document-key form.
/// </summary>
internal static class LegacyKeyCase
{
    public static bool IsProfileTable(Type entity) => typeof(IProfileScopedEntity).IsAssignableFrom(entity);

    /// <inheritdoc cref="LegacyIdCase.Stored"/>
    public static string? Stored(Type entity, string? key) =>
        IsProfileTable(entity) ? LegacyIdCase.StoredDocumentKey(key) : LegacyIdCase.Stored(key);

    /// <inheritdoc cref="LegacyIdCase.Stored"/>
    public static string? Stored<TEntity>(string? key) => Stored(typeof(TEntity), key);

    /// <inheritdoc cref="LegacyIdCase.LookupForms(string)"/>
    public static IReadOnlyList<string> LookupForms<TEntity>(string key) =>
        IsProfileTable(typeof(TEntity)) ? LegacyIdCase.DocumentKeyLookupForms(key) : LegacyIdCase.LookupForms(key);

    /// <inheritdoc cref="LegacyIdCase.LookupForms(IEnumerable{string})"/>
    public static string[] LookupForms<TEntity>(IEnumerable<string> keys) =>
        IsProfileTable(typeof(TEntity)) ? LegacyIdCase.DocumentKeyLookupForms(keys) : LegacyIdCase.LookupForms(keys);
}
