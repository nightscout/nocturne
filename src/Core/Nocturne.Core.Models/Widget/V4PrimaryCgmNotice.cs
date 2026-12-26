using System.Text.Json.Serialization;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.Widget;

/// <summary>Why the current glucose may not be the primary CGM's.</summary>
public class V4PrimaryCgmNotice
{
    /// <summary><see cref="PrimaryCgmState.NotSending"/> or <see cref="PrimaryCgmState.NotInUse"/>.</summary>
    [JsonPropertyName("state")]
    public PrimaryCgmState State { get; set; }

    /// <summary>The name of the CGM. Null when the caller may not read devices.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }
}
