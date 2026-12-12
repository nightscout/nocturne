using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// What the sensor's own reports say of its readings (docs/alerts/engine-semantics.md §4). A state
/// other than <see cref="Ok"/> leaves the glucose leaves unknown, whatever value the reading has.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SensorState>))]
public enum SensorState
{
    [EnumMember(Value = "warming_up"), JsonStringEnumMemberName("warming_up")] WarmingUp,
    [EnumMember(Value = "ok"), JsonStringEnumMemberName("ok")] Ok,
    [EnumMember(Value = "calibration_needed"), JsonStringEnumMemberName("calibration_needed")] CalibrationNeeded,
    [EnumMember(Value = "error"), JsonStringEnumMemberName("error")] Error,
    [EnumMember(Value = "expired"), JsonStringEnumMemberName("expired")] Expired,

    /// <summary>The newest reading arrived with no glucose value. The host sets it, not a source.</summary>
    [EnumMember(Value = "no_value"), JsonStringEnumMemberName("no_value")] NoValue,
}

/// <param name="State">The state the source reported.</param>
/// <param name="Since">When it began, where the source says; null when it does not.</param>
/// <param name="Until">
/// When the host stops counting the report; null for <see cref="SensorState.NoValue"/>, which lasts as
/// long as its reading. The engine reads a state whose <paramref name="Until"/> has passed as the
/// <paramref name="OnceLapsed"/> state, or as no state when there is none.
/// </param>
/// <param name="OnceLapsed">
/// The state that holds once <paramref name="Until"/> has passed: the <see cref="SensorState.NoValue"/> of a
/// newest reading with no value, which a reported state replaces while it counts.
/// </param>
public sealed record SensorStateSnapshot(
    SensorState State, DateTime? Since, DateTime? Until = null, LapsedSensorState? OnceLapsed = null);

/// <summary>The sensor's state once a reported one has lapsed. It does not lapse.</summary>
/// <param name="State">The state that holds once the reported one has lapsed.</param>
/// <param name="Since">When it began; null when that is not known.</param>
public sealed record LapsedSensorState(SensorState State, DateTime? Since);
