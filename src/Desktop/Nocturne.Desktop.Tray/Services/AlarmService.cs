using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Nocturne.Widget.Contracts.Live;

namespace Nocturne.Desktop.Tray.Services;

/// <summary>
/// Handles glucose alarms by showing Windows toast notifications.
/// Uses Windows App SDK AppNotification API for native toast support.
/// </summary>
public sealed class AlarmService : IDisposable
{
    private bool _initialized;

    public void Initialize()
    {
        if (_initialized) return;

        var manager = AppNotificationManager.Default;
        manager.NotificationInvoked += OnNotificationInvoked;
        manager.Register();
        _initialized = true;
    }

    public void HandleAlarm(LiveAlarm alarm)
    {
        if (alarm.Cleared)
        {
            ClearAlarmToasts();
            return;
        }

        ShowAlarmToast(alarm);
    }

    private static void ShowAlarmToast(LiveAlarm alarm)
    {
        var builder = new AppNotificationBuilder()
            .AddText(alarm.Title ?? "Glucose Alarm")
            .AddText(alarm.Message ?? "Check your glucose level")
            .SetTag("nocturne-alarm")
            .SetGroup("glucose-alarms");

        if (alarm.Urgent)
        {
            builder.SetScenario(AppNotificationScenario.Urgent);
        }

        var notification = builder.BuildNotification();
        AppNotificationManager.Default.Show(notification);
    }

    private static void ClearAlarmToasts()
    {
        _ = AppNotificationManager.Default.RemoveByGroupAsync("glucose-alarms");
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        // Toast was clicked -- no-op, the flyout shows current data if opened.
    }

    public void Dispose()
    {
        if (_initialized)
        {
            AppNotificationManager.Default.Unregister();
        }
    }
}
