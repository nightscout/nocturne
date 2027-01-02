using System.Collections.Concurrent;
using Nocturne.Tv.Core;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Setup;
using Nocturne.Tv.Core.Sites;
using Nocturne.Tv.Core.Speech;
using Tizen.NUI;
using Tizen.System;
using Timer = Tizen.NUI.Timer;

namespace Nocturne.Tv;

/// <summary>
/// The TV app. Its own screen shows only when someone opens it. After that it stays behind what is playing,
/// and draws alerts over it.
/// </summary>
internal sealed class TvApp : NUIApplication, ISetupActions
{
    internal const string LogTag = "NOCTURNETV";

    private const uint TickMilliseconds = 50;

    private const string ArtApp = "org.tizen.art-app";

    private static readonly TimeSpan CheckAppsEvery = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SaveAgainEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ReadGlucoseEvery = TimeSpan.FromMinutes(1);

    /// <summary>A site that takes in many readings tells of each of them.</summary>
    private static readonly TimeSpan ReadGlucoseAtMostEvery = TimeSpan.FromSeconds(10);

    private readonly ConcurrentQueue<Action> _posted = new();
    private readonly VoiceGuide _voice = new(new Speaker(), () => Now, TizenLog);
    private readonly Presence _presence = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private TvStorage _storage = null!;
    private AlertScreen _alerts = null!;
    private AlertFollower _follower = null!;
    private AlertOverlay _overlay = null!;
    private SetupWindow _setup = null!;
    private ScreenSpeech _speech = null!;
    private Timer _tick = null!;
    private DateTimeOffset _checkAppsAt;
    private DateTimeOffset _saveAgainAt;
    private DateTimeOffset _readGlucoseAt;
    private DateTimeOffset _glucoseReadAt;
    private Guid? _charted;
    private bool _displayOn = true;
    private ScreenView _shown = new([], []);
    private bool _speaks;
    private bool _saysAgain;

    /// <summary>Whether the stored links are followed. They are not yet when the storage failed as the app started.</summary>
    private bool _followsStored;

    private static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
    private static readonly System.Diagnostics.Stopwatch SinceStart = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>
    /// A clock that only goes forward. A TV sets its own after it starts, and a card that is up then would stay
    /// or go by the difference.
    /// </summary>
    private static DateTimeOffset Now => StartedAt + SinceStart.Elapsed;

    protected override void OnCreate()
    {
        base.OnCreate();
        TizenLog($"Started on .NET {Environment.Version}");
        FontClient.Instance.AddCustomFontDirectory(Tizen.Applications.Application.Current.DirectoryInfo.Resource + "fonts");
        _storage = new TvStorage(Tizen.Applications.Application.Current.DirectoryInfo.Data);
        _alerts = new AlertScreen(_storage.Settings);
        _follower = new AlertFollower(_alerts, _storage, () => Now, _posted.Enqueue);
        _overlay = new AlertOverlay(
            key =>
            {
                AskAgain(key);
                _alerts.Press(key, Now);
            }, key => _alerts.Release(key, Now), _alerts.Drawn);
        _setup = new SetupWindow(GetDefaultWindow(), new SetupScreen(this, _posted.Enqueue), key =>
        {
            _presence.Used(Now);
            AskAgain(key);
        });
        _speech = new ScreenSpeech(_voice);
        FollowStored();
        _setup.Open();
        _presence.Opened(Now);

        _tick = new Timer(TickMilliseconds);
        _tick.Tick += (_, _) =>
        {
            Tick();
            return true;
        };
        _tick.Start();
    }

    protected override void OnAppControlReceived(Tizen.Applications.AppControlReceivedEventArgs e)
    {
        base.OnAppControlReceived(e);
        _setup.Open();
        _presence.Opened(Now);
        _speech.ForgetOwn();
        _readGlucoseAt = Now;
    }

    protected override void OnTerminate()
    {
        _tick.Stop();
        base.OnTerminate();
    }

    private void Tick()
    {
        Guard("Watch", Watch);
        while (_posted.TryDequeue(out var action))
            Guard("Posted", action);
        Guard("Overlay", () =>
        {
            var view = _shown = _alerts.View(Now);
            _overlay.Draw(view, Now);
            if ((view.Cards.Count > 0 || (_setup.IsOpen && (_speaks || _presence.Learns(Now)))) && Now >= _checkAppsAt)
            {
                _checkAppsAt = Now + CheckAppsEvery;
                _ = CheckAppsAsync();
            }
        });
        foreach (var request in _alerts.TakeRequests())
        {
            if (request is PlaySound)
                _speech.WaitUntil(Now + AlertSound.Length);
            Guard("Request", () => Do(request));
        }

        Guard("Keyboard", _setup.WatchKeyboard);
        Guard("Setup", () => _setup.Draw(Now, _alerts.Theme));
        // Last, so that the card and the sound of an alert come before its words.
        Guard("Speech", Speak);
        if (Now >= _saveAgainAt)
        {
            _saveAgainAt = Now + SaveAgainEvery;
            Guard("Storage", SaveAgain);
        }

        // Someone who opens the page of a person waits for their chart.
        if (_setup.Charted != _charted)
        {
            _charted = _setup.Charted;
            if (_charted is not null)
                _readGlucoseAt = Now;
        }

        // Only the app's own screen shows it.
        if (_setup.IsOpen && Now >= _readGlucoseAt)
        {
            _glucoseReadAt = Now;
            _readGlucoseAt = Now + ReadGlucoseEvery;
            Guard("Glucose", () => _ = _follower.ReadGlucoseAsync(_charted));
        }
    }

    /// <summary>Reads aloud what changed on the screen, while the Voice Guide of the TV is on.</summary>
    private void Speak()
    {
        var again = _saysAgain;
        _saysAgain = false;
        var speaks = _displayOn && _voice.IsOn();
        if (!speaks)
        {
            if (_speaks)
                _voice.Stop();
            _speaks = false;
            return;
        }

        if (!_speaks)
        {
            _speech.Forget();
            _presence.Wake(Now);
        }

        _speaks = true;
        _speech.Show(_presence.IsInFront ? _setup.View : null, _shown, DateTimeOffset.UtcNow, Now, again, _presence.ViewerAt(_overlay.IsVisible, Now));
    }

    private void AskAgain(RemoteKey key) => _saysAgain |= key is RemoteKey.Up or RemoteKey.Down;

    private void SaveAgain()
    {
        _storage.SaveAgain();
        FollowStored();
    }

    /// <summary>Takes over what is stored, once it could be read.</summary>
    private void FollowStored()
    {
        if (_followsStored || !_storage.WasRead)
            return;
        _followsStored = true;
        _alerts.Settings = _storage.Settings;
        foreach (var link in _storage.Links)
            StartFollowing(link);
    }

    private void Watch()
    {
        var on = IsDisplayOn();
        if (on != _displayOn)
            TizenLog(on ? "Display on" : "Display off");
        _displayOn = on;
        if (_alerts.Watch(on, DateTimeOffset.UtcNow, Now))
        {
            TizenLog("Back after a pause");
            _follower.ReadNow();
            _readGlucoseAt = Now;
        }
    }

    /// <summary>
    /// Asks which apps the TV has in front. Art Mode is one of them, and a TV that does not tell counts as not showing it.
    /// </summary>
    private async Task CheckAppsAsync()
    {
        var art = false;
        bool? own = null;
        try
        {
            foreach (var app in await Tizen.Applications.ApplicationManager.GetRunningApplicationsAsync().ConfigureAwait(false))
            {
                using (app)
                {
                    var isInFront = app.State == Tizen.Applications.ApplicationRunningContext.AppState.Foreground;
                    art |= app.ApplicationId == ArtApp && isInFront;
                    if (app.ApplicationId == Current.ApplicationInfo.ApplicationId)
                        own = isInFront;
                }
            }
        }
        catch (Exception ex)
        {
            TizenLog($"Apps unknown: {ex.Message}");
        }

        _posted.Enqueue(() =>
        {
            _alerts.ArtMode = art;
            if (own is { } isInFront)
                _presence.Take(isInFront, _overlay.IsVisible, Now);
        });
    }

    /// <summary>A TV that does not tell counts as on: an alert kept back by mistake is worse than one on a dark screen.</summary>
    private static bool IsDisplayOn()
    {
        try
        {
            return Display.State != DisplayState.Off;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// Runs one part of the work, so that its failure does not stop the others. An exception that leaves a timer
    /// or a key event ends the app, and with it every later alert.
    /// </summary>
    internal static bool Guard(string what, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex)
        {
            TizenLog($"{what} failed: {ex}");
            return false;
        }
    }

    private void Do(ScreenRequest request)
    {
        if (request is not PlaySound sound)
        {
            _ = _follower.DoAsync(request);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                AlertSound.Play();
                _posted.Enqueue(() => _alerts.Sounded(sound.Alert));
            }
            catch (Exception ex)
            {
                TizenLog($"No sound: {ex.Message}");
            }
        });
    }

    private void StartFollowing(SiteLink link)
    {
        var (client, signal) = Connect(link);
        _follower.Follow(client, signal);
    }

    private (SiteClient Client, ISiteSignal Signal) Connect(SiteLink link)
    {
        var client = new SiteClient(_http, link, _storage, () => Now);
        return (client, new SiteSignal(client, () => _posted.Enqueue(ReadGlucoseSoon)));
    }

    private void ReadGlucoseSoon()
    {
        var soon = _glucoseReadAt + ReadGlucoseAtMostEvery;
        if (soon < _readGlucoseAt)
            _readGlucoseAt = soon;
    }

    /// <summary>Never takes a token, an address or a name: other apps can read the log.</summary>
    internal static void TizenLog(string text) => Tizen.Log.Info(LogTag, text);

    IReadOnlyList<FollowedPerson> ISetupActions.People => _alerts.People(Now);

    AlertScreenSettings ISetupActions.Settings
    {
        get => _alerts.Settings;
        set
        {
            _alerts.Settings = value;
            _storage.Settings = value;
        }
    }

    bool ISetupActions.WasRead => _storage.WasRead;

    bool ISetupActions.Saved => _storage.Saved;

    bool ISetupActions.Follows(Uri address) => _follower.Addresses.Contains(address);

    PhonePage? ISetupActions.OpenPhonePage(Func<string, bool, Task<PhoneAnswer>> answer) => PhonePage.Open(PhonePage.HomeAddress(), answer);

    Task<SitePairing> ISetupActions.StartPairingAsync(Uri address, bool mayAcknowledge, CancellationToken ct) =>
        SitePairing.StartAsync(_http, address, mayAcknowledge, Now, ct);

    Task<(PairingOutcome Outcome, SiteLink? Link)> ISetupActions.WaitForPairingAsync(SitePairing pairing, CancellationToken ct) =>
        pairing.WaitAsync(() => Now, ct);

    void ISetupActions.Follow(SiteLink link)
    {
        _storage.Save(link);
        StartFollowing(link);
        _readGlucoseAt = Now;
    }

    void ISetupActions.Abandon(SiteLink link) => _ = SitePairing.EndAsync(_http, link);

    void ISetupActions.Rename(Guid person, string name) => _ = _follower.RenameAsync(person, name);

    void ISetupActions.Disconnect(Guid person) => _ = _follower.DisconnectAsync(person);

    SiteLink? ISetupActions.LinkOf(Guid person) => _follower.LinkOf(person);

    void ISetupActions.Replace(SiteLink link) => _ = ReplaceAsync(link);

    private async Task ReplaceAsync(SiteLink link)
    {
        await _follower.ReplaceAsync(link, Connect).ConfigureAwait(false);
        _posted.Enqueue(() => _readGlucoseAt = Now);
    }

    IReadOnlyCollection<ChartPart> ISetupActions.PartsOf(Guid person) => _storage.PartsOf(person);

    void ISetupActions.Switch(Guid person, ChartPart part) => _storage.Switch(person, part);

    private static void Main(string[] args)
    {
        Speaker.TakeOver();
        new TvApp().Run(args);
    }
}
