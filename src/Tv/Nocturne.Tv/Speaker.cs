using Nocturne.Tv.Core.Speech;
using Tizen.Uix.Tts;

namespace Nocturne.Tv;

/// <summary>
/// Reads text aloud with the voice of the TV, for someone who turned on its Voice Guide. Without that it stays silent, and
/// says nothing. An alert does not depend on it: its card and its sound come first, also when the voice fails.
/// </summary>
internal sealed class Speaker
{
    private const string English = "en_US";

    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(1);

    /// <summary>After this a voice that did not get ready is asked again.</summary>
    private static readonly TimeSpan TryAgainAfter = TimeSpan.FromSeconds(30);

    /// <summary>How long a text waits for the voice. Read later, an alert would be taken for a new one.</summary>
    private static readonly TimeSpan WaitFor = TimeSpan.FromSeconds(10);

    private readonly List<(string Text, DateTimeOffset At)> _waiting = [];
    private TtsClient? _client;
    private string? _language;
    private bool _isPreparing;
    private bool _isOn;
    private DateTimeOffset _checkAt = DateTimeOffset.MinValue;
    private DateTimeOffset _tryAt = DateTimeOffset.MinValue;
    private DateTimeOffset _notBefore = DateTimeOffset.MinValue;

    /// <summary>
    /// Keeps the screen reader of the TV off the windows of the app, before the first is made. It knows nothing of what
    /// is drawn on them, and would cut off an alert to say that a window came up.
    /// </summary>
    public static void TakeOver() =>
        TvApp.Guard("Screen reader", Tizen.NUI.Accessibility.Accessibility.BridgeDisableAutoInit);

    /// <summary>Whether the Voice Guide of the TV is on. It can change at any time, in the settings of the TV or by a shortcut of its remote.</summary>
    public bool IsOn(DateTimeOffset now)
    {
        if (now < _checkAt)
            return _isOn;
        _checkAt = now + CheckEvery;
        _isOn = false;
        try
        {
            if (_client is null && now >= _tryAt)
            {
                _tryAt = now + TryAgainAfter;
                var client = new TtsClient { CurrentMode = Mode.ScreenReader };
                client.ErrorOccurred += (_, e) => TvApp.TizenLog($"Voice failed: {e.ErrorValue}");
                _client = client;
            }

            _isOn = _client?.IsScreenReaderOn == true;
        }
        catch (Exception ex)
        {
            TvApp.TizenLog($"No voice: {ex.Message}");
        }

        return _isOn;
    }

    /// <summary>Lets the sound of an alert end first.</summary>
    public void WaitUntil(DateTimeOffset time) => _notBefore = time;

    public void Say(Utterance utterance, DateTimeOffset now)
    {
        if (utterance.Interrupts)
            Stop();
        if (utterance.Text.Length > 0)
            _waiting.Add((utterance.Text, now));
    }

    /// <summary>Hands over what waits, once the voice is ready. Call it at every tick.</summary>
    public void Speak(DateTimeOffset now)
    {
        _waiting.RemoveAll(w => now - w.At >= WaitFor);
        if (_client is not { } client || _waiting.Count == 0 || now < _notBefore)
            return;
        switch (client.CurrentState)
        {
            case State.Created when !_isPreparing || now >= _tryAt:
                (_isPreparing, _tryAt) = (true, now + TryAgainAfter);
                client.Prepare();
                break;
            case State.Ready or State.Playing or State.Paused:
                _isPreparing = false;
                // The words are English, which the voice of another language would make a mess of.
                _language ??= client.GetSupportedVoices().Any(v => v.Language == English) ? English : "";
                // Gone also when the voice does not take them, or it would be asked at every tick.
                var texts = _waiting.ToList();
                _waiting.Clear();
                foreach (var (text, _) in texts)
                    client.AddText(text, _language.Length > 0 ? _language : null, (int)Voice.Auto, 0);
                if (client.CurrentState != State.Playing)
                    client.Play();
                break;
        }
    }

    /// <summary>Ends what is being said, and drops what waits.</summary>
    public void Stop()
    {
        _waiting.Clear();
        if (_client?.CurrentState is State.Playing or State.Paused)
            TvApp.Guard("Voice", _client.Stop);
    }
}
