using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Connectors;

/// <summary>Who sent a record, as the connections list attributes it.</summary>
public abstract record RecordOrigin
{
    private RecordOrigin()
    {
    }

    /// <summary>The records one of <paramref name="GrantIds"/> inserted.</summary>
    public sealed record Credentials(IReadOnlyList<Guid> GrantIds) : RecordOrigin;

    /// <summary>
    /// The records whose data source, or whose device when they have none, is <paramref name="Key"/>, and that no
    /// app or token inserted.
    /// </summary>
    public sealed record Handle(string Key) : RecordOrigin;
}

/// <summary>Which records the reader may see.</summary>
/// <param name="Models">The model types whose records the reader may see. Every other type is left out.</param>
/// <param name="SpanCategories">The <see cref="StateSpanCategory"/> names of the state spans the reader may see.</param>
public sealed record ReadableRecords(IReadOnlySet<Type> Models, IReadOnlyCollection<string> SpanCategories);

/// <summary>Why the app does not show a stored record.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RecordHiddenReason>))]
public enum RecordHiddenReason
{
    /// <summary>Nocturne found that another source sent the same record, and shows that one.</summary>
    [EnumMember(Value = "copyOfAnother"), JsonStringEnumMemberName("copyOfAnother")] CopyOfAnother,

    /// <summary>A glucose reading from a time for which Nocturne uses the readings of another source.</summary>
    [EnumMember(Value = "otherStreamUsed"), JsonStringEnumMemberName("otherStreamUsed")] OtherStreamUsed,
}

/// <summary>One stored record, and when it was stored.</summary>
/// <param name="EventTime">When the record happened, by its uploader's clock.</param>
/// <param name="HiddenBy">Null for a record the app shows.</param>
/// <param name="Record">The record as the model the API serves it as.</param>
public sealed record ArrivedRecord(
    Guid Id, DateTime EventTime, DateTime ArrivedAt, RecordHiddenReason? HiddenBy, object Record);

/// <summary>The last stored records of one model type, the last stored first.</summary>
public sealed record ArrivedRecords(Type Model, IReadOnlyList<ArrivedRecord> Records);
