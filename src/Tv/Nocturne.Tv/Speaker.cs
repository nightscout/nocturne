using Nocturne.Tv.Core.Speech;
using Tizen.NUI.Accessibility;
using Tizen.Uix.Tts;

namespace Nocturne.Tv;

/// <summary>The speech service of the TV, with the voice and the settings of its Voice Guide.</summary>
internal sealed class Speaker : ISpeaker
{
    private TtsClient? _client;
    private string? _language;

    public event Action<int>? Ended;

    public event Action? Failed;

    // The TV stays in its playing state after the last text.
    public SpeakerState State => _client?.CurrentState switch
    {
        Tizen.Uix.Tts.State.Created => SpeakerState.New,
        Tizen.Uix.Tts.State.Ready or Tizen.Uix.Tts.State.Playing or Tizen.Uix.Tts.State.Paused => SpeakerState.Ready,
        _ => SpeakerState.Unavailable,
    };

    public bool IsGuideOn => _client!.IsScreenReaderOn;

    /// <summary>
    /// Keeps the screen reader of the TV off the windows of the app, before the first is made. It knows nothing of what
    /// is drawn on them, and would cut off an alert to say that a window came up.
    /// </summary>
    public static void TakeOver() => TvApp.Guard("Screen reader", Accessibility.BridgeDisableAutoInit);

    public void Connect()
    {
        _client?.Dispose();
        _client = null;
        var client = new TtsClient();
        try
        {
            client.CurrentMode = Mode.ScreenReader;
        }
        catch
        {
            client.Dispose();
            throw;
        }

        client.UtteranceCompleted += (_, e) => Ended?.Invoke(e.UtteranceId);
        client.ErrorOccurred += (_, e) =>
        {
            TvApp.TizenLog($"Voice failed: {e.ErrorValue}");
            Failed?.Invoke();
        };
        _client = client;
    }

    public void Prepare() => _client!.Prepare();

    public int Add(string text)
    {
        _language ??= LanguageOf(_client!);
        return _client!.AddText(text, _language.Length > 0 ? _language : null, (int)Voice.Auto, 0);
    }

    public void Play() => _client!.Play();

    public void Stop() => _client!.Stop();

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
