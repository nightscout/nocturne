namespace Nocturne.Core.Models.Authorization;

/// <summary>
/// What a credential needs beside its subject to read that subject's in-app notifications: the text of one
/// repeats the record it is about, so it is read with a scope that reads the record. The list
/// (<c>NotificationsController</c>), the live push (<c>DataHub</c>) and the bridge's copy of it follow this map.
/// </summary>
/// <remarks>
/// Every member has <see cref="Scope.DeviceNotify"/>, so a signed-in member reads their alerts and messages
/// whatever their role shows them.
/// </remarks>
public static class NotificationReadScopes
{
    /// <summary>Notices about the site, the software and the subject's own access, which name no record.</summary>
    public const string General = "general";

    /// <summary>Alerts, whose text carries the value that fired them.</summary>
    public const string Alerts = "alerts";

    /// <summary>Notices with a text or a name that a person or an app wrote.</summary>
    public const string Messages = "messages";

    public const string Glucose = "glucose";

    public const string Meals = "meals";

    public const string Therapy = "therapy";

    /// <summary>The scopes of which any one reads each kind; <see cref="General"/> asks for none.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Kinds = new Dictionary<string, string[]>
    {
        [General] = [],
        [Alerts] = [Scope.AlertsRead, Scope.GlucoseRead, Scope.DeviceNotify],
        [Messages] = [Scope.AlertsRead, Scope.DeviceNotify],
        [Glucose] = [Scope.GlucoseRead],
        [Meals] = [Scope.FoodRead, Scope.TreatmentsRead],
        [Therapy] = [Scope.TherapyRead],
    };

    public static readonly IReadOnlyDictionary<InAppNotificationType, string> KindByType =
        new Dictionary<InAppNotificationType, string>
        {
            [InAppNotificationType.AlertFiring] = Alerts,
            [InAppNotificationType.AlertUnevaluable] = Alerts,
            [InAppNotificationType.AlertHeld] = Alerts,
            [InAppNotificationType.AlertChannelNotSending] = Messages,
            [InAppNotificationType.AlertsDeviceClockAhead] = Messages,
            [InAppNotificationType.ExternalOperator] = Messages,
            [InAppNotificationType.ExternalApp] = Messages,
            [InAppNotificationType.MembershipRequested] = Messages,
            [InAppNotificationType.ApiKeyRefused] = Messages,
            [InAppNotificationType.ConnectorInsulinUnread] = Messages,
            [InAppNotificationType.ApiKeyStoredInRecords] = Messages,
            [InAppNotificationType.SystemFallbackFailed] = Messages,
            [InAppNotificationType.GlucoseCompressionLowReview] = Glucose,
            [InAppNotificationType.MealMatchingSuggestedMatch] = Meals,
            [InAppNotificationType.ProfileRawMmolValues] = Therapy,
            [InAppNotificationType.TeamStaffWaiting] = General,
            [InAppNotificationType.TeamStaffJoined] = General,
            [InAppNotificationType.TeamRenamed] = General,
            [InAppNotificationType.SystemUpdateAvailable] = General,
            [InAppNotificationType.SystemReleaseInstalled] = General,
            [InAppNotificationType.SystemInstanceKeyChanged] = General,
            [InAppNotificationType.SystemInstanceKeyChangedPlatform] = General,
            [InAppNotificationType.SystemKeyRingUnencrypted] = General,
            [InAppNotificationType.SystemDatabaseDiskLow] = General,
            [InAppNotificationType.SystemRelayEnding] = General,
            [InAppNotificationType.SystemRelayOutage] = General,
            [InAppNotificationType.SystemRelayDiscordNotLinked] = General,
            [InAppNotificationType.DataRejectedUploads] = General,
            [InAppNotificationType.MembershipApproved] = General,
            [InAppNotificationType.MembershipDenied] = General,
            [InAppNotificationType.SharingLinkRotated] = General,
            [InAppNotificationType.ApiKeyRotation] = General,
            [InAppNotificationType.ConnectorDeviceClockDeviation] = General,
            [InAppNotificationType.ConnectorDeclaredZoneChanged] = General,
            [InAppNotificationType.ConnectorSourceEnding] = General,
            [InAppNotificationType.ConnectorFingerSticksOnly] = General,
            [InAppNotificationType.ConnectorSignInNeeded] = General,
        };

    /// <summary>The kind of a notification by its wire type; <see cref="Messages"/> for a type with no entry.</summary>
    public static string KindOf(string type) =>
        EnumWireNames<InAppNotificationType>.Parse(type) is { } known ? KindByType.GetValueOrDefault(known, Messages) : Messages;

    /// <summary>The kinds <paramref name="grantedScopes"/> read.</summary>
    public static IReadOnlyList<string> KindsReadBy(IReadOnlySet<string> grantedScopes) =>
        [.. Kinds.Where(kind => kind.Value.Length == 0 || kind.Value.Any(scope => Scope.Satisfies(grantedScopes, scope))).Select(kind => kind.Key)];
}
