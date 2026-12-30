using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Models.Responses;

/// <summary>Whether one part of the answer to a phone that follows could be read.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FollowPartStatus>))]
public enum FollowPartStatus
{
    /// <summary>The server could not read this part now. Nothing is known about it.</summary>
    [EnumMember(Value = "failed"), JsonStringEnumMemberName("failed")]
    Failed,

    /// <summary>The part was read, and what it holds is what the server has.</summary>
    [EnumMember(Value = "read"), JsonStringEnumMemberName("read")]
    Read,

    /// <summary>The caller's permissions do not include this part. Asking again gives the same.</summary>
    [EnumMember(Value = "not_permitted"), JsonStringEnumMemberName("not_permitted")]
    NotPermitted,
}

/// <summary>
/// What a phone that sounds for someone else asks for in one request. Each part has a status of its own: a
/// part that was not read has no value, never an empty list, so that a phone cannot take "not known" for "no
/// open alert".
/// </summary>
public class FollowResponse
{
    /// <summary>The server's time when it began to read the parts.</summary>
    public DateTime ServerTime { get; set; }

    public FollowReadings Readings { get; set; } = new();

    public FollowOpenAlerts OpenAlerts { get; set; } = new();

    /// <summary>The version of what <c>GET /api/v4/alert-rules</c> serves about how each rule is set.</summary>
    public FollowVersion AlertRules { get; set; } = new();

    /// <summary>
    /// The version of what <c>GET /api/v4/alerts/dnd/windows/active</c> serves. A window that starts or ends
    /// changes it too. The recurring Do Not Disturb schedule, which <c>GET /api/v4/tenant-alert-settings</c> serves,
    /// does not.
    /// </summary>
    public FollowVersion DndWindows { get; set; } = new();

    public FollowCheckInPart CheckIn { get; set; } = new();
}

/// <summary>The sensor readings since the time the phone named.</summary>
public class FollowReadings
{
    public FollowPartStatus Status { get; set; }

    /// <summary>
    /// The readings <c>GET /api/v4/glucose/sensor/trusted</c> lists from <see cref="From"/> on, newest first.
    /// Null when they were not read. <c>createdAt</c> of each is when it arrived at the server.
    /// A reading whose <c>mgdl</c> is 0 has no value: it is not a low, and it does not show that the sensor still
    /// sends values.
    /// </summary>
    public List<SensorGlucose>? Items { get; set; }

    /// <summary>
    /// Where <see cref="Items"/> begins: the server left out no reading dated at or after this time. Null when
    /// they were not read.
    /// </summary>
    public DateTime? From { get; set; }

    /// <summary>
    /// Whether the answer does not reach back to the time the phone named, because that is too long ago or
    /// there were too many readings. The older ones are left out. Null when the readings were not read.
    /// </summary>
    public bool? Truncated { get; set; }

    /// <summary>
    /// The time of the newest reading that is left out because it is dated more than five minutes after the
    /// server's time. The phone that sent it has a wrong clock, so there can be readings when
    /// <see cref="Items"/> is empty. Null when there is none, and when the readings were not read.
    /// </summary>
    public DateTime? DatedAhead { get; set; }
}

/// <summary>The alerts that are open on the server.</summary>
public class FollowOpenAlerts
{
    public FollowPartStatus Status { get; set; }

    /// <summary>
    /// What <c>GET /api/v4/alerts/active</c> lists. Empty when no alert is open. Null when they were not read,
    /// which says nothing about whether one is open.
    /// </summary>
    public List<ActiveExcursionResponse>? Items { get; set; }
}

/// <summary>Whether something the phone keeps a copy of has changed.</summary>
public class FollowVersion
{
    public FollowPartStatus Status { get; set; }

    /// <summary>
    /// Text to compare with the one the phone last saw, and nothing else. A different one means that the phone
    /// must fetch again, and then keep this version, not one read after the fetch. Null when it was not read,
    /// which says nothing about whether it changed.
    /// </summary>
    public string? Version { get; set; }
}

/// <summary>What the server last heard from a phone that uploads for the wearer.</summary>
public class FollowCheckInPart
{
    public FollowPartStatus Status { get; set; }

    /// <summary>
    /// The newest check-in, however old. Null with the status <c>read</c> when the caller can see none: no app
    /// sent one, or the caller sees only the last 24 hours and there was none in them. A missing check-in does
    /// not prove that a phone is off.
    /// </summary>
    public FollowCheckIn? Latest { get; set; }
}

/// <summary>One check-in of an uploading phone: its newest uploader snapshot.</summary>
public class FollowCheckIn
{
    /// <summary>When the phone made it, by the phone's clock.</summary>
    public DateTime Time { get; set; }

    /// <summary>When it arrived at the server.</summary>
    public DateTime ReceivedAt { get; set; }

    /// <summary>The phone's battery level from 0 to 100. Null when the app did not send one.</summary>
    public int? BatteryPercent { get; set; }

    /// <summary>
    /// The app that sent it, as it names itself. More than one phone can upload, so a client that knows which
    /// app the wearer uses compares this.
    /// </summary>
    public string? App { get; set; }

    /// <summary>The device, as the app names it.</summary>
    public string? Device { get; set; }

    /// <summary>Where it came from, as the app or the data source that brought it names itself.</summary>
    public string? DataSource { get; set; }
}
