namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     The record types a pull leaves as they are, because their switch is off or the run was not asked for them. Of a
///     document that holds several records, such as a meal bolus with a note, only the others are written. What is stored
///     of a type named here is not written, changed or deleted, whatever the document says of it, also when the source
///     edited or deleted it: a looping app edits a dose by deleting it and sending it again, so to follow the one without
///     the other would lose the dose.
/// </summary>
/// <remarks>
///     Ambient so that the publisher, the service and the store between the connector and the split of a document
///     do not each pass it on. Work that outlives the scope reads none.
/// </remarks>
public static class SwitchedOffRecords
{
    private static readonly AsyncLocal<Scope?> Current = new();
    private static readonly IReadOnlySet<Type> None = new HashSet<Type>();

    /// <summary>The record types of the innermost open scope, or none.</summary>
    public static IReadOnlySet<Type> Types => Innermost is { } scope ? scope.Types : None;

    /// <summary>Counts what the store wrote of one document: a record of each of the types.</summary>
    public static void CountWritten(IEnumerable<Type> written) => Innermost?.Count(written);

    /// <summary>Names the record types, in place of those of an enclosing scope, until the scope is disposed.</summary>
    public static Scope Open(IReadOnlySet<Type> types) => Current.Value = new Scope(types, Current.Value);

    private static Scope? Innermost => Current.Value is { Closed: false } scope ? scope : null;

    /// <summary>One open scope, with what was written in it.</summary>
    public sealed class Scope(IReadOnlySet<Type> types, Scope? prior) : IDisposable
    {
        private readonly Dictionary<Type, int> _written = [];
        private bool _counts;

        internal IReadOnlySet<Type> Types => types;

        internal bool Closed { get; private set; }

        internal void Count(IEnumerable<Type> written)
        {
            _counts = true;
            foreach (var type in written)
                _written[type] = _written.GetValueOrDefault(type) + 1;
        }

        /// <summary>How many records of <paramref name="asked"/> were written, or null when the store wrote no document at all.</summary>
        public int? WrittenOf(IEnumerable<Type> asked) => _counts ? asked.Sum(type => _written.GetValueOrDefault(type)) : null;

        public void Dispose()
        {
            Closed = true;
            Current.Value = prior;
        }
    }
}
