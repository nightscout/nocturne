using Nocturne.API.Middleware.Handlers;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Auth.RefusedKeys;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Notifications.External;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.Platform.InstanceKey;
using Nocturne.API.Services.Platform.Releases;
using Nocturne.API.Services.Relay;
using Nocturne.API.Services.Timezones;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.API.Services.Uploads;
using Nocturne.API.Services.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.NotificationTemplates;

/// <summary>
/// Extension class that registers all built-in <see cref="NotificationTemplate"/> instances into a
/// <see cref="NotificationTemplateRegistry"/> at startup. Built-in types include tracker alerts,
/// meal-match suggestions, migration prompts, and admin/system notifications.
/// </summary>
public static class BuiltInNotificationTemplates
{
    public static NotificationTemplateRegistry AddBuiltInTemplates(
        this NotificationTemplateRegistry registry)
    {
        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.MealMatchingSuggestedMatch,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Info,
            Icon = "utensils",
            Source = "meal-matching"
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.GlucoseCompressionLowReview,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Info,
            Icon = "info",
            Source = "compression-low-engine"
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.MembershipRequested,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = true,
            DefaultUrgency = NotificationUrgency.Info,
            Icon = "user-plus",
            Source = "membership"
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.MembershipApproved,
            Category = NotificationCategory.Informational,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Info,
            Icon = "check-circle",
            Source = "membership"
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.SharingLinkRotated,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Info,
            Icon = "link",
            Source = "sharing"
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.TeamRenamed,
            Category = NotificationCategory.Informational,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Info,
            Icon = "users",
            Source = TeamRenameAnnouncer.Source
        });

        foreach (var (type, source, alwaysInBell) in new (InAppNotificationType, string, AlwaysInBellReason?)[]
                 {
                     (InAppNotificationType.TeamStaffWaiting, TeamStaffAnnouncer.WaitingSource, AlwaysInBellReason.Safety),
                     (InAppNotificationType.TeamStaffJoined, TeamStaffAnnouncer.JoinedSource, null),
                 })
        {
            registry.Register(new NotificationTemplate
            {
                Type = type,
                Category = NotificationCategory.Informational,
                NamesSubject = false,
                DefaultUrgency = NotificationUrgency.Info,
                Icon = "users",
                Source = source,
                AlwaysInBell = alwaysInBell
            });
        }

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.ProfileRawMmolValues,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "alert-triangle",
            Source = "profile"
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.MembershipDenied,
            Category = NotificationCategory.Informational,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Info,
            Icon = "x-circle",
            Source = "membership"
        });

        foreach (var type in new[] { InAppNotificationType.ExternalOperator, InAppNotificationType.ExternalApp })
        {
            registry.Register(new NotificationTemplate
            {
                Type = type,
                Category = NotificationCategory.Informational,
                NamesSubject = false,
                DefaultUrgency = NotificationUrgency.Info,
                Icon = ExternalNotificationService.Icon,
            });
        }

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.SystemUpdateAvailable,
            Category = NotificationCategory.Informational,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Info,
            Icon = "refresh-cw",
            Source = ReleaseNoticeJob.Source,
            DefaultActions = [ReleaseNotesAction()]
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.SystemReleaseInstalled,
            Category = NotificationCategory.Informational,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Info,
            Icon = "gift",
            Source = ReleaseNoticeJob.Source,
            DefaultActions = [ReleaseNotesAction()]
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.SystemInstanceKeyChanged,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "key-round",
            Source = InstanceKeyChangeService.Source
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.SystemInstanceKeyChangedPlatform,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "key-round",
            Source = InstanceKeyChangeService.Source,
            DefaultActions =
            [
                new NotificationActionDto
                {
                    ActionId = NotificationActionId.OpenPlatformSettings.ToWireString(),
                    Label = NotificationLabel.OpenPlatformSettings.ToWireString(),
                    Icon = "key-round",
                    Variant = "default"
                }
            ]
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.SystemKeyRingUnencrypted,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "key-round",
            Source = KeyRingNoticeJob.Source
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.SystemDatabaseDiskLow,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "database",
            Source = LowDiskNoticeJob.Source,
            AlwaysInBell = AlwaysInBellReason.Safety
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.SystemRelayEnding,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "radio-tower",
            Source = RelayEndingNoticeJob.Source,
            AlwaysInBell = AlwaysInBellReason.Safety
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.SystemRelayOutage,
            Category = NotificationCategory.Alert,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Urgent,
            Icon = "radio-tower",
            Source = RelayOutageNoticeJob.Source,
            AlwaysInBell = AlwaysInBellReason.Safety
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.SystemFallbackFailed,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "radio-tower",
            Source = RelayNoticeOutbox.Source,
            AlwaysInBell = AlwaysInBellReason.Safety
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.SystemRelayDiscordNotLinked,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "radio-tower",
            Source = RelayDiscordNotice.Source,
            AlwaysInBell = AlwaysInBellReason.Safety
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.ApiKeyRotation,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            Icon = "key"
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.ApiKeyStoredInRecords,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "key",
            Source = RemoveStoredCredentialsJob.NoticeSource
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.ApiKeyRefused,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "key",
            Source = RefusedKeyNotifier.Source,
            DefaultActions =
            [
                new NotificationActionDto
                {
                    ActionId = NotificationActionId.ManageKeys.ToWireString(),
                    Label = NotificationLabel.ManageKeys.ToWireString(),
                }
            ]
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.AlertChannelNotSending,
            Category = NotificationCategory.Alert,
            NamesSubject = true,
            AlwaysInBell = AlwaysInBellReason.Safety
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.AlertsDeviceClockAhead,
            Category = NotificationCategory.Alert,
            NamesSubject = false,
            AlwaysInBell = AlwaysInBellReason.Safety
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.AlertFiring,
            Category = NotificationCategory.Alert,
            NamesSubject = false,
            AlwaysInBell = AlwaysInBellReason.AlertRuleChannel,
            RaisedOnDevice = true,
            MirroredToDevices = false
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.AlertUnevaluable,
            Category = NotificationCategory.Alert,
            NamesSubject = false,
            AlwaysInBell = AlwaysInBellReason.Safety,
            RaisedOnDevice = true
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.AlertHeld,
            Category = NotificationCategory.Alert,
            NamesSubject = false,
            AlwaysInBell = AlwaysInBellReason.Safety,
            RaisedOnDevice = true
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.ConnectorDeviceClockDeviation,
            Category = NotificationCategory.Informational,
            NamesSubject = false
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.ConnectorDeclaredZoneChanged,
            Category = NotificationCategory.Informational,
            NamesSubject = false
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.ConnectorSignInNeeded,
            Category = NotificationCategory.ActionRequired,
            DefaultUrgency = NotificationUrgency.Warn,
            NamesSubject = false,
            Icon = "plug",
            Source = ConnectorSignInNotices.Source,
            DefaultActions =
            [
                new NotificationActionDto
                {
                    ActionId = NotificationActionId.OpenConnectors.ToWireString(),
                    Label = NotificationLabel.OpenConnectors.ToWireString(),
                    Icon = "plug",
                    Variant = "default"
                }
            ]
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.ConnectorSourceEnding,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "cloud-off",
            Source = MyLifeEndingNoticeJob.Source
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.ConnectorFingerSticksOnly,
            Category = NotificationCategory.ActionRequired,
            NamesSubject = false,
            DefaultUrgency = NotificationUrgency.Warn,
            Icon = "droplet",
            Source = FingerSticksOnlyNoticeJob.Source
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.ConnectorInsulinUnread,
            Category = NotificationCategory.ActionRequired,
            DefaultUrgency = NotificationUrgency.Warn,
            NamesSubject = false,
            Icon = "alert-triangle",
            Source = "connector-unread",
            DefaultActions =
            [
                new NotificationActionDto
                {
                    ActionId = NotificationActionId.OpenConnectors.ToWireString(),
                    Label = NotificationLabel.OpenConnectors.ToWireString(),
                    Icon = "plug",
                    Variant = "default"
                }
            ]
        });

        registry.Register(new NotificationTemplate
        {
            Type = InAppNotificationType.DataRejectedUploads,
            Category = NotificationCategory.Informational,
            NamesSubject = false
        });

        return registry;
    }

    private static NotificationActionDto ReleaseNotesAction() => new()
    {
        ActionId = NotificationActionId.ReleaseNotes.ToWireString(),
        Label = NotificationLabel.ReleaseNotes.ToWireString(),
        Icon = "info",
        Variant = "default"
    };
}
