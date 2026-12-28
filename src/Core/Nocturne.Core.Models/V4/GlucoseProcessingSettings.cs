namespace Nocturne.Core.Models.V4;

/// <summary>How a tenant's glucose is processed and shown.</summary>
/// <param name="Preferred">Which value of a reading that has both is shown; null for the one it was sent with.</param>
/// <param name="SourceDefaults">The processing of a reading that names none, by where it came from. The first match counts.</param>
public sealed record GlucoseProcessingSettings(
    GlucoseProcessing? Preferred, IReadOnlyList<GlucoseProcessingSourceDefault> SourceDefaults)
{
    /// <summary>The most source rules a site can have: more than the devices and apps that upload glucose to one.</summary>
    public const int MaxSourceDefaults = 100;

    public static readonly GlucoseProcessingSettings Unset = new(null, []);
}

public class GlucoseProcessingSourceDefault
{
    public required string Match { get; set; }
    public required string Field { get; set; }
    public required GlucoseProcessing Processing { get; set; }
}
