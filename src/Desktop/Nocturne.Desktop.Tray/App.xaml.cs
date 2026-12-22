using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Nocturne.Desktop.Tray.Services;
using Nocturne.Desktop.Tray.TrayIcon;
using Nocturne.Desktop.Tray.Views;
using Nocturne.Widget.Contracts;
using Nocturne.Widget.Contracts.Live;
using Nocturne.Widget.Infrastructure.Windows;

namespace Nocturne.Desktop.Tray;

/// <summary>
/// Application entry point. Manages single-instance behavior, OIDC auth,
/// service wiring, and the tray icon lifecycle.
///
/// Uses ICredentialStore from Widget.Contracts for secure token storage,
/// sharing the WindowsCredentialStore implementation with the Windows 11 widget.
/// </summary>
public partial class App : Application
{
    private SettingsService _settingsService = null!;
    private ICredentialStore _credentialStore = null!;
    private OidcAuthService _authService = null!;
    private NocturneClient _nocturneClient = null!;
    private LiveSummary _live = null!;
    private string? _liveServerUrl;
    private SettingsWindow? _settingsWindow;
    private GlucoseStateService _glucoseState = null!;
    private AlarmService _alarmService = null!;
    private TrayIconManager _trayIcon = null!;
    private FlyoutWindow _flyoutWindow = null!;

    private Window _hiddenWindow = null!;

    public App()
    {
        this.InitializeComponent();
    }

    private static void Log(string message) => TrayLog.Write(message);

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Log("OnLaunched started");

            // Clean up legacy protocol handler registration from previous versions.
            try
            {
                ActivationRegistrationManager.UnregisterForProtocolActivation("nocturne-tray", "");
            }
            catch
            { /* Ignore if not registered */
            }

            // Ensure single instance
            var mainInstance = AppInstance.FindOrRegisterForKey("NocturneTray");
            if (!mainInstance.IsCurrent)
            {
                Log("Secondary instance, exiting");
                System.Diagnostics.Process.GetCurrentProcess().Kill();
                return;
            }

            // Initialize services
            _settingsService = new SettingsService();
            await _settingsService.LoadAsync();
            Log("Settings loaded");

            // Use shared WindowsCredentialStore with tray-specific target names
            _credentialStore = new WindowsCredentialStore(
                NullLogger<WindowsCredentialStore>.Instance,
                "Nocturne.Tray.OAuth",
                "Nocturne.Tray.DeviceAuth"
            );

            _authService = new OidcAuthService(
                _settingsService, _credentialStore, new TrayLogger<OidcAuthService>());
            _glucoseState = new GlucoseStateService();
            _nocturneClient = new NocturneClient(_settingsService, _authService);
            _live = new LiveSummary(
                _nocturneClient,
                new SignalRHubConnectionFactory(),
                new LiveSummaryOptions("Nocturne.Desktop.Tray")
                {
                    PollInterval = TimeSpan.FromSeconds(_settingsService.Settings.PollingIntervalSeconds),
                },
                TimeProvider.System,
                new TrayLogger<LiveSummary>()
            );
            _alarmService = new AlarmService();
            _alarmService.Initialize();
            Log("Services initialized");

            // Create a hidden window (required by WinUI 3 for the app to stay alive)
            _hiddenWindow = new Window { Title = "Nocturne Tray" };
            Log(
                $"Hidden window created, Content={_hiddenWindow.Content}, XamlRoot={_hiddenWindow.Content?.XamlRoot}"
            );

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_hiddenWindow);
            ShowWindow(hwnd, SW_HIDE);
            Log("Window hidden");

            // Set up tray icon
            _trayIcon = new TrayIconManager(_hiddenWindow.Content?.XamlRoot);
            Log("TrayIconManager created");
            _trayIcon.FlyoutRequested += OnFlyoutRequested;
            _trayIcon.SettingsRequested += OnSettingsRequested;
            _trayIcon.ExitRequested += OnExitRequested;
            _trayIcon.ForceCreate();
            await DrawIconAsync(() => _trayIcon.SetConnectingAsync(_settingsService.Settings));
            Log("Tray icon ForceCreate done");

            // Create flyout window
            _flyoutWindow = new FlyoutWindow(_glucoseState, _settingsService.Settings);
            Log("FlyoutWindow created");

            // Wire up data events
            _live.ReadFinished += OnReadFinished;
            _live.AlarmRaised += OnAlarm;
            _live.ConnectionChanged += OnConnectionChanged;
            _glucoseState.StateChanged += () => _hiddenWindow.DispatcherQueue.TryEnqueue(OnStateChanged);

            // Wire auth state changes to connect/disconnect
            _authService.AuthStateChanged += OnAuthStateChanged;

            Log($"HasServerUrl={_settingsService.HasServerUrl}");
            if (_settingsService.HasServerUrl && await _credentialStore.HasCredentialsAsync())
            {
                Log("Has credentials, initializing auth");
                await _authService.InitializeAsync();
            }

            await FollowSessionAsync();
            if (!_authService.IsAuthenticated)
            {
                Log("Not signed in to a server, showing settings");
                ShowSettings();
            }
            Log("OnLaunched completed");
        }
        catch (Exception ex)
        {
            Log($"EXCEPTION in OnLaunched: {ex}");
        }
    }

    /// <summary>
    /// Makes the live summary run for the server the person is signed in to, or not at all. Runs on the UI thread, and
    /// forgets the readings of the last server before it waits for anything. Glucose alarms stop with the session, so
    /// unless the person signed out, an end while it was running opens Settings.
    /// </summary>
    private async Task FollowSessionAsync()
    {
        var serverUrl = _authService.IsAuthenticated ? _settingsService.Settings.ServerUrl : null;
        var running = _liveServerUrl;
        _liveServerUrl = serverUrl;

        if (serverUrl is null)
        {
            var stopped = _live.StopAsync();
            _glucoseState.Clear();
            if (running is not null && !_authService.SignedOutByPerson)
            {
                // Queued, because the settings window that saved another server is still open during this call.
                _hiddenWindow.DispatcherQueue.TryEnqueue(ShowSettings);
            }

            await stopped;
        }
        else if (running is null)
        {
            _live.Start();
            await DrawIconAsync(() => _trayIcon.SetConnectingAsync(_settingsService.Settings));

            // The first reading, or a sign-out, may have come while the icon was drawn.
            if (_glucoseState.CurrentReading is not null || _liveServerUrl is null)
            {
                OnStateChanged();
            }
        }
        else if (running != serverUrl)
        {
            var restarted = _live.RestartAsync();
            _glucoseState.Clear();
            await restarted;
        }
    }

    private void OnReadFinished(SummaryRead read)
    {
        if (read is not { Succeeded: true, Latest: { } latest })
        {
            // The reading on screen is older now.
            _hiddenWindow.DispatcherQueue.TryEnqueue(() =>
            {
                if (_glucoseState.CurrentReading is not null)
                {
                    OnStateChanged();
                }
            });
            return;
        }

        _hiddenWindow.DispatcherQueue.TryEnqueue(
            DispatcherQueuePriority.Normal,
            () =>
            {
                // A sign-out or a new server may have come between the read and this turn of the UI thread.
                if (_live.LastRead?.Latest == latest)
                {
                    _glucoseState.Apply(latest.Summary, _settingsService.Settings.ChartHours);
                }
            }
        );
    }

    private void OnAlarm(LiveAlarm alarm)
    {
        _hiddenWindow.DispatcherQueue.TryEnqueue(
            DispatcherQueuePriority.High,
            () =>
            {
                _alarmService.HandleAlarm(alarm);
            }
        );
    }

    private void OnConnectionChanged(bool isConnected)
    {
        _hiddenWindow.DispatcherQueue.TryEnqueue(
            DispatcherQueuePriority.Normal,
            () =>
            {
                _glucoseState.IsConnected = isConnected;
                _flyoutWindow.UpdateConnectionStatus(isConnected);
            }
        );
    }

    private void OnAuthStateChanged()
    {
        _hiddenWindow.DispatcherQueue.TryEnqueue(
            DispatcherQueuePriority.Normal,
            async () => await FollowSessionAsync()
        );
    }

    private async void OnStateChanged()
    {
        await DrawIconAsync(() => _trayIcon.UpdateAsync(
            _glucoseState.CurrentReading, _settingsService.Settings, _authService.IsAuthenticated));
        _flyoutWindow.RefreshContent();
    }

    /// <summary>A draw that fails leaves the icon as it was, and does not stop what the caller does next.</summary>
    private static async Task DrawIconAsync(Func<Task> draw)
    {
        try
        {
            await draw();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log($"The tray icon could not be drawn ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private void OnFlyoutRequested(object? sender, EventArgs e)
    {
        _flyoutWindow.Toggle();
    }

    private void OnSettingsRequested(object? sender, EventArgs e)
    {
        ShowSettings();
    }

    private void ShowSettings()
    {
        if (_settingsWindow is { } open)
        {
            open.BringToFront();
            return;
        }

        var settingsWindow = new SettingsWindow(_settingsService, _authService);
        _settingsWindow = settingsWindow;
        settingsWindow.Closed += (_, _) => _settingsWindow = null;
        settingsWindow.SettingsSaved += async (_, _) =>
        {
            await FollowSessionAsync();
            if (_authService.IsAuthenticated)
            {
                // The chart hours may have changed, and the thresholds and unit are applied by a redraw.
                _live.RequestRead();
                OnStateChanged();
            }
        };
        settingsWindow.BringToFront();
    }

    private async void OnExitRequested(object? sender, EventArgs e)
    {
        await _live.DisposeAsync();
        _authService.Dispose();
        _alarmService.Dispose();
        _trayIcon.Dispose();
        _glucoseState.Dispose();
        _hiddenWindow.Close();
        Environment.Exit(0);
    }

    private const int SW_HIDE = 0;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
