using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.Connectors.Glooko.Configurations;

/// <summary>
///     The ways to read an account. Each stores the same record under another id, so the records of a time are read in
///     one of them only.
/// </summary>
public enum GlookoReadMode
{
    [EnumMember(Value = "v2"), JsonStringEnumMemberName("v2")]
    V2,
    [EnumMember(Value = "v3"), JsonStringEnumMemberName("v3")]
    V3,

    /// <summary>Glooko's granular sync (<see cref="GlookoConnectorConfiguration.UseSsv2Sync"/>).</summary>
    [EnumMember(Value = "ssv2"), JsonStringEnumMemberName("ssv2")]
    Ssv2,
}

/// <summary>
///     The mode the stored records are read in (<see cref="ConnectorVendorStateKeys.ReadMode"/>). A setting that names
///     another one waits until a person confirms the change, which deletes what the new mode reads again.
/// </summary>
/// <param name="Mode">The mode in use.</param>
/// <param name="From">
///     Where the records of the mode start, when the change to it left older ones of another mode; null when it left none.
/// </param>
/// <param name="NotBefore">
///     By kind of record (<see cref="Services.GlookoModeKinds"/>), the time before which a run stores none, because another mode stored it.
/// </param>
/// <param name="NotReadAgain">
///     The kinds that were turned off at the change, so their records of another mode stayed. A person is asked about one
///     when it is turned on.
/// </param>
/// <param name="SplitDays">
///     The days on which a change so far left records of one mode before a time of day and has another store those after it.
/// </param>
/// <param name="Importing">Whether no full read has succeeded since the last change, so records it deleted can be missing.</param>
/// <param name="DeleteStopped">
///     Whether a change began to delete and did not end. Records are missing then, and the change waits whatever is stored.
/// </param>
public sealed record GlookoReadState(
    [property: JsonConverter(typeof(JsonStringEnumConverter<GlookoReadMode>))] GlookoReadMode Mode,
    DateTime? From = null, IReadOnlyDictionary<string, DateTime>? NotBefore = null,
    IReadOnlyList<string>? NotReadAgain = null, IReadOnlyList<DateTime>? SplitDays = null,
    bool Importing = false, bool DeleteStopped = false)
{
    /// <summary>
    ///     <see cref="SplitDays"/>, and the days on which a kind starts at a time of day (<see cref="NotBefore"/>): what is
    ///     stored of it before that time is of another mode.
    /// </summary>
    [JsonIgnore]
    public IEnumerable<DateTime> DaysOfTwoModes => (SplitDays ?? []).Union(
        (NotBefore ?? new Dictionary<string, DateTime>()).Values.Where(at => at.TimeOfDay != TimeSpan.Zero).Select(at => at.Date));

    /// <summary>What <paramref name="stored"/> says, or null when it says nothing that can be read.</summary>
    public static GlookoReadState? Read(JsonNode? stored)
    {
        try
        {
            return stored?.Deserialize<GlookoReadState>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this)!;
}
