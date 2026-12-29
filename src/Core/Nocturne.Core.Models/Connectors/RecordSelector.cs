namespace Nocturne.Core.Models.Connectors;

/// <summary>
/// The records a delete or a re-import release selects: those a source produced, by either origin
/// handle, or those a set of credentials inserted.
/// </summary>
/// <remarks>
/// Two credentials can name the same handle, so only <see cref="ByWriters"/> selects one
/// credential's records apart from another's.
/// </remarks>
public abstract record RecordSelector
{
    private RecordSelector()
    {
    }

    /// <summary>The scope the delete's bulk audit summary is recorded under.</summary>
    public abstract string Scope { get; }

    public static RecordSelector ForSource(string source, SourcePart? part = null) => new BySource(source, part);

    public static RecordSelector ForWriters(IReadOnlyCollection<Guid> grantIds) =>
        grantIds.Count == 0
            ? throw new ArgumentException("A writer selector needs at least one grant id.", nameof(grantIds))
            : new ByWriters([.. grantIds.Distinct().Order()]);

    /// <summary>
    /// The rows whose <c>data_source</c> or <c>device</c> is <paramref name="Source"/>, or only the
    /// <paramref name="Part"/> of them.
    /// </summary>
    public sealed record BySource(string Source, SourcePart? Part = null) : RecordSelector
    {
        public override string Scope => Part switch
        {
            null => $"data_source={Source}",
            { From: { } from } => $"data_source={Source};from={from:yyyy-MM-ddTHH:mm:ssZ}",
            _ => $"data_source={Source};from=start",
        };
    }

    /// <summary>The rows whose <c>writer_grant_id</c> is one of <paramref name="GrantIds"/>.</summary>
    public sealed record ByWriters(IReadOnlyList<Guid> GrantIds) : RecordSelector
    {
        public override string Scope => $"writer_grant_id={string.Join(',', GrantIds)}";
    }
}
