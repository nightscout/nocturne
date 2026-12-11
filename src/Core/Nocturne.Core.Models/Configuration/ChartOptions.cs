using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Configuration;

/// <summary>How a chart draws predictions. The wire names are what a saved preference or clock face holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PredictionDisplayMode>))]
public enum PredictionDisplayMode
{
    [EnumMember(Value = "cone"), JsonStringEnumMemberName("cone")] Cone,
    [EnumMember(Value = "lines"), JsonStringEnumMemberName("lines")] Lines,
    [EnumMember(Value = "main"), JsonStringEnumMemberName("main")] Main,
    [EnumMember(Value = "iob"), JsonStringEnumMemberName("iob")] Iob,
    [EnumMember(Value = "zt"), JsonStringEnumMemberName("zt")] Zt,
    [EnumMember(Value = "uam"), JsonStringEnumMemberName("uam")] Uam,
    [EnumMember(Value = "cob"), JsonStringEnumMemberName("cob")] Cob,
}

/// <summary>How a chart colours its glucose line or points. The wire names are what a saved preference or clock face holds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ChartColorMode>))]
public enum ChartColorMode
{
    [EnumMember(Value = "continuous"), JsonStringEnumMemberName("continuous")] Continuous,
    [EnumMember(Value = "threshold"), JsonStringEnumMemberName("threshold")] Threshold,
    [EnumMember(Value = "single"), JsonStringEnumMemberName("single")] Single,
}

/// <summary>
/// The numbers a chart or clock element setting may take, which every editor offers and the checks of
/// <see cref="UserDisplayPreferences"/> and <see cref="ClockElement"/> accept.
/// </summary>
public class ChartOptionsDto
{
    /// <summary>The hours a summary or chart element may read.</summary>
    public IReadOnlyList<int> Hours { get; set; } = ClockElement.OfferedHours;

    /// <summary>The minutes ahead a forecast element may read.</summary>
    public IReadOnlyList<int> MinutesAhead { get; set; } = ClockElement.OfferedMinutesAhead;

    /// <summary>The minutes ahead a chart may draw predictions.</summary>
    public IReadOnlyList<int> PredictionMinutes { get; set; } = ClockElement.OfferedPredictionMinutes;
}

/// <summary>
/// Pulls <see cref="PredictionDisplayMode"/> and <see cref="ChartColorMode"/> into the generated client,
/// which is where the web reads the modes from; the web never reads this response.
/// </summary>
public class ChartModesMetadata
{
    public IReadOnlyList<PredictionDisplayMode> PredictionDisplayModes { get; set; } = Enum.GetValues<PredictionDisplayMode>();

    public IReadOnlyList<ChartColorMode> ColorModes { get; set; } = Enum.GetValues<ChartColorMode>();
}
