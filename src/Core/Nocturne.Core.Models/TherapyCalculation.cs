using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// A place that shows a calculation a <see cref="MissingTherapySetting"/> can turn off. The widget
/// members are off only for a tenant whose loop does not upload the value itself, since the widget
/// shows an uploaded value when there is one.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<TherapyCalculation>))]
public enum TherapyCalculation
{
    [EnumMember(Value = "insulin_on_board_chart"), JsonStringEnumMemberName("insulin_on_board_chart")]
    InsulinOnBoardChart,

    [EnumMember(Value = "insulin_on_board_retrospective"), JsonStringEnumMemberName("insulin_on_board_retrospective")]
    InsulinOnBoardRetrospective,

    [EnumMember(Value = "insulin_on_board_widget"), JsonStringEnumMemberName("insulin_on_board_widget")]
    InsulinOnBoardWidget,

    [EnumMember(Value = "carbs_on_board_chart"), JsonStringEnumMemberName("carbs_on_board_chart")]
    CarbsOnBoardChart,

    [EnumMember(Value = "carbs_on_board_retrospective"), JsonStringEnumMemberName("carbs_on_board_retrospective")]
    CarbsOnBoardRetrospective,

    [EnumMember(Value = "carbs_on_board_widget"), JsonStringEnumMemberName("carbs_on_board_widget")]
    CarbsOnBoardWidget,

    [EnumMember(Value = "forecast"), JsonStringEnumMemberName("forecast")]
    Forecast,

    [EnumMember(Value = "compression_low_detection"), JsonStringEnumMemberName("compression_low_detection")]
    CompressionLowDetection,
}
