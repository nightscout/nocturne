using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Nocturne.API.Reports;

[Description(
    "goals: the person's goals as steps over time, one row per step: when it came into force, when it ended (the start of "
    + "the next step, or when it was retired), its value under its fact's field in the display unit, its comparison, its due "
    + "date and when it was reached. Times are cut to the range. A proposed goal is not drawn until it is accepted, and a "
    + "declined goal never is.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GoalsParameters : ReportDatasetParameters
{
    public const string Name = "goals";

    [JsonIgnore]
    public override string DatasetName => Name;

    [Description("Only the goals of one fact: its dataset and field, as the goal facts list names them. Optional; every goal when missing. With 'goal', the fact of that goal, which names the field a chart layer draws.")]
    [DisplayName("Fact")]
    public GoalFactParameter? Fact { get; init; }

    [Description("Only one goal, by its id, and the steps it follows. Optional; every goal when missing. A chart layer of one goal also sends its 'fact', or the field to draw in 'y'.")]
    [DisplayName("Goal")]
    public string? Goal { get; init; }
}

[Description("A fact a goal compares: a period fact of a dataset.")]
[DisplayName("Fact")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GoalFactParameter
{
    [Description("The dataset of the fact, such as glucose_statistics.")]
    [JsonRequired]
    public string Dataset { get; init; } = "";

    [Description("The fact: a period fact of the dataset, such as timeInRangePercent.")]
    [JsonRequired]
    public string Field { get; init; } = "";
}
