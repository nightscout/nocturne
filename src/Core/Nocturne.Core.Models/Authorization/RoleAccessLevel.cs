using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// How much a role lets its members do, judged from its actual permissions rather than its name,
/// since a seeded role's permissions can be edited.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<RoleAccessLevel>))]
public enum RoleAccessLevel
{
    /// <summary>Reads only, plus control of the member's own devices and proposing goals, which an owner decides.</summary>
    ReadOnly,

    /// <summary>Reads, plus logging treatments, managing alerts and setting up data sources.</summary>
    ReadAndLogTreatments,

    /// <summary>Anything more: settings, therapy, other data, or who has access.</summary>
    Manage,
}

public static class RoleAccessLevels
{
    private static readonly HashSet<string> CaretakingWrites =
        [Scope.TreatmentsReadWrite, Scope.AlertsReadWrite, Scope.ConnectorsReadWrite];

    /// <returns>Null for a role that grants nothing.</returns>
    public static RoleAccessLevel? Of(IReadOnlyCollection<string> permissions)
    {
        if (permissions.Count == 0)
            return null;
        if (permissions.All(IsRead))
            return RoleAccessLevel.ReadOnly;
        if (permissions.All(p => IsRead(p) || CaretakingWrites.Contains(p)))
            return RoleAccessLevel.ReadAndLogTreatments;
        return RoleAccessLevel.Manage;
    }

    private static bool IsRead(string permission) =>
        permission.EndsWith(".read", StringComparison.Ordinal)
        || permission is Scope.DeviceNotify or Scope.DeviceActuate or Scope.GoalsWrite;
}
