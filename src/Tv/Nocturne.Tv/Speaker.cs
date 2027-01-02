using System.Diagnostics;
using Nocturne.Tv.Core.Speech;
using Tizen.NUI.Accessibility;
using Tizen.Uix.Tts;

namespace Nocturne.Tv;

/// <summary>
/// The voice of the TV, for someone who turned on its Voice Guide. Without that it says nothing.
/// </summary>
/// <remarks>
/// Its calls wait for another program of the TV, on the thread that draws the alerts. One that takes long is not asked
/// again for a while: an alert that nobody hears read still has its card and its sound.
/// </remarks>
internal sealed class Speaker : IVoice
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RestFor = TimeSpan.FromMinutes(2);

    /// <summary>After this a voice that failed or did not get ready is asked again.</summary>
    private static readonly TimeSpan TryAgainAfter = TimeSpan.FromSeconds(15);

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TtsClient? _client;
    private string? _language;
    private bool _isOn;
    private TimeSpan _checkAt;
    private TimeSpan _tryAt;
    private TimeSpan _prepareAt;
    private TimeSpan _saysUntil;
    private int? _saying;

    /// <summary>Whether this TV says when a text ends. It does not say when something else cuts one off.</summary>
    private bool _tellsEnd;
    private bool _ended;
    private bool _cutOff;
    private bool _failed;

    /// <summary>
    /// Keeps the screen reader of the TV off the windows of the app, before the first is made. It knows nothing of what
    /// is drawn on them, and would cut off an alert to say that a window came up.
    /// </summary>
    public static void TakeOver() => TvApp.Guard("Screen reader", Accessibility.BridgeDisableAutoInit);

    /// <summary>
    /// Whether the Voice Guide of the TV is on. It can change at any time. The voice gets ready as soon as it is, as the
    /// first thing to say can be an alert.
    /// </summary>
    public bool IsOn()
    {
        if (_clock.Elapsed < _checkAt)
            return _isOn;
        _checkAt = _clock.Elapsed + CheckEvery;
        var wasOn = _isOn;
        _isOn = false;
        TvApp.Guard("Voice Guide", () =>
        {
            _client ??= Connect();
            _isOn = _client?.IsScreenReaderOn == true;
            // Someone who turns it on, perhaps because it went silent, is not kept waiting.
            if (_isOn && !wasOn)
                (_tryAt, _prepareAt, _failed) = (TimeSpan.Zero, TimeSpan.Zero, false);
            if (_isOn && _clock.Elapsed >= _tryAt && _clock.Elapsed >= _prepareAt && _client!.CurrentState == Tizen.Uix.Tts.State.Created)
            {
                _prepareAt = _clock.Elapsed + TryAgainAfter;
                _client.Prepare();
            }
        });
        return _isOn;
    }

    public VoiceState State
    {
        get
        {
            if (_failed)
            {
                (_failed, _saying) = (false, null);
                _tryAt = Later(TryAgainAfter);
            }

            // The TV stays in its playing state after the last text, so only the end of the text tells.
            if (_saying is not null && _clock.Elapsed < _saysUntil)
                return VoiceState.Speaking;
            if (_saying is not null)
                (_saying, _cutOff) = (null, _tellsEnd && !_ended);
            return _clock.Elapsed >= _tryAt && _client?.CurrentState is Tizen.Uix.Tts.State.Ready or Tizen.Uix.Tts.State.Playing or Tizen.Uix.Tts.State.Paused
                ? _cutOff ? VoiceState.CutOff : VoiceState.Ready
                : VoiceState.NotReady;
        }
    }

    public bool Say(string text)
    {
        var said = false;
        TvApp.Guard("Voice", () =>
        {
            // Also when it is silent: a text that was added and did not play would come first.
            if (!InTime(_client!.Stop))
                return;
            _language ??= LanguageOf(_client);
            var id = 0;
            if (!InTime(() => id = _client.AddText(text, _language.Length > 0 ? _language : null, (int)Voice.Auto, 0)))
                return;
            // About twice as long as the voice takes, as someone can have set it to speak slowly.
            (_saying, _ended, _cutOff) = (id, false, false);
            _saysUntil = _clock.Elapsed + TimeSpan.FromSeconds(4 + (0.2 * text.Length));
            InTime(_client.Play);
            said = true;
        });
        if (said)
            return true;
        _saying = null;
        _tryAt = Later(TryAgainAfter);
        return false;
    }

    public void Stop()
    {
        (_saying, _cutOff) = (null, false);
        if (_client is { } client && !TvApp.Guard("Voice", () => InTime(client.Stop)))
            _tryAt = Later(TryAgainAfter);
    }

    private TimeSpan Later(TimeSpan after) => _clock.Elapsed + after is var at && at > _tryAt ? at : _tryAt;

    /// <summary>Calls the voice. False when it took so long that it gets a rest.</summary>
    private bool InTime(Action call)
    {
        var start = _clock.Elapsed;
        call();
        if (_clock.Elapsed - start < SlowAfter)
            return true;
        TvApp.TizenLog($"Voice is slow: {(_clock.Elapsed - start).TotalMilliseconds:F0} ms");
        _tryAt = Later(RestFor);
        return false;
    }

    private TtsClient Connect()
    {
        var client = new TtsClient { CurrentMode = Mode.ScreenReader };
        client.UtteranceCompleted += (_, e) =>
        {
            if (e.UtteranceId == _saying)
                (_saysUntil, _ended, _tellsEnd) = (TimeSpan.Zero, true, true);
        };
        client.ErrorOccurred += (_, e) =>
        {
            TvApp.TizenLog($"Voice failed: {e.ErrorValue}");
            _failed = true;
        };
        return client;
    }

    /// <summary>The words are English, which the voice of another language would make a mess of.</summary>
    private static string LanguageOf(TtsClient client)
    {
        try
        {
            return client.GetSupportedVoices().Select(v => v.Language).Where(l => l.StartsWith("en", StringComparison.Ordinal))
                .OrderBy(l => l != "en_US").FirstOrDefault() ?? "";
        }
        catch (Exception ex)
        {
            TvApp.TizenLog($"No list of voices: {ex.Message}");
            return "";
        }
    }
}
