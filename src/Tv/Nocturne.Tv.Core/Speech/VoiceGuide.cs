namespace Nocturne.Tv.Core.Speech;

/// <summary>
/// The voice of the TV, for someone who turned on its Voice Guide. Without that it says nothing.
/// </summary>
/// <remarks>
/// The calls to the service wait for it on the thread that draws the alerts. When one takes long, the service gets a
/// rest: an alert that nobody hears read still has its card and its sound.
/// </remarks>
public sealed class VoiceGuide : IVoice
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(1);

    /// <summary>After this the TV is asked again when it could not tell whether its Voice Guide is on.</summary>
    public static readonly TimeSpan ConnectAgainAfter = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan PrepareAgainAfter = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan RestFor = TimeSpan.FromMinutes(2);

    private readonly ISpeaker _speaker;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string> _log;
    private bool _isConnected;
    private bool _isOn;
    private DateTimeOffset _checkAt;
    private DateTimeOffset _prepareAt;
    private DateTimeOffset _restUntil;

    private TextState _text = TextState.Said;
    private int _number;
    private DateTimeOffset _endsBy;

    /// <summary>Whether this TV says when a text ends.</summary>
    private bool _tellsEnd;

    /// <summary>Whether the service did not answer as it was told to begin, so that it may not have.</summary>
    private bool _isUnsure;

    public VoiceGuide(ISpeaker speaker, Func<DateTimeOffset> now, Action<string> log)
    {
        (_speaker, _now, _log) = (speaker, now, log);
        speaker.Ended += number =>
        {
            if (_text == TextState.Speaking && number == _number)
                (_text, _tellsEnd) = (TextState.Said, true);
        };
        speaker.Failed += () =>
        {
            if (_text == TextState.Speaking)
                _text = TextState.Failed;
        };
    }

    public bool IsReady => _now() >= _restUntil && _speaker.State == SpeakerState.Ready;

    public TextState Text =>
        _text != TextState.Speaking || _now() < _endsBy ? _text : _tellsEnd || _isUnsure ? TextState.CutOff : TextState.Said;

    /// <summary>
    /// Whether the Voice Guide of the TV is on. It can change at any time. The voice gets ready as soon as it is, as the
    /// first thing to say can be an alert.
    /// </summary>
    public bool IsOn()
    {
        if (_now() < _checkAt)
            return _isOn;
        _checkAt = _now() + CheckEvery;
        var wasOn = _isOn;
        try
        {
            if (!_isConnected)
                Connect();
            _isOn = _speaker.IsGuideOn;
            // Someone who turns it on, perhaps because it went silent, is not kept waiting.
            if (_isOn && !wasOn)
            {
                (_restUntil, _prepareAt) = (default, default);
                if (_speaker.State == SpeakerState.Unavailable)
                    Connect();
            }
        }
        catch (NotSupportedException ex)
        {
            _log($"No voice: {ex.Message}");
            _checkAt = DateTimeOffset.MaxValue;
        }
        catch (Exception ex)
        {
            _log($"Voice Guide unknown: {ex}");
            _checkAt = _now() + ConnectAgainAfter;
        }

        if (_isOn && _speaker.State == SpeakerState.New && _now() >= _prepareAt && _now() >= _restUntil)
        {
            _prepareAt = _now() + PrepareAgainAfter;
            Call("prepare", _speaker.Prepare);
        }

        return _isOn;
    }

    private void Connect()
    {
        _isConnected = false;
        _speaker.Connect();
        _isConnected = true;
    }

    public bool Say(string text)
    {
        _text = TextState.Failed;
        // Also when it is silent: a text that was added and did not play would come first.
        if (Call("stop", _speaker.Stop) != Answer.InTime || Call("add", () => _number = _speaker.Add(text)) != Answer.InTime)
            return false;
        var played = Call("play", _speaker.Play);
        if (played == Answer.Refused)
            return false;
        // One that was slow can speak all the same, and would say it twice if it were asked again.
        _isUnsure = played == Answer.None;
        // About twice as long as the voice takes, as someone can have set it to speak slowly.
        _endsBy = _now() + TimeSpan.FromSeconds(4 + (0.2 * text.Length));
        _text = TextState.Speaking;
        return true;
    }

    public void Stop()
    {
        _text = TextState.Said;
        if (_isConnected && _now() >= _restUntil)
            Call("stop", _speaker.Stop);
    }

    private enum Answer
    {
        InTime,

        /// <summary>It did it, but slowly.</summary>
        Late,

        /// <summary>It said at once that it does not.</summary>
        Refused,

        /// <summary>It did not answer for so long that the call ended.</summary>
        None,
    }

    private Answer Call(string what, Action call)
    {
        var start = _now();
        var failed = false;
        try
        {
            call();
        }
        catch (Exception ex)
        {
            failed = true;
            _log($"Voice, {what}: {ex.Message}");
        }

        var took = _now() - start;
        if (took < SlowAfter)
            return failed ? Answer.Refused : Answer.InTime;
        _log($"Voice, {what}: took {took.TotalMilliseconds:F0} ms");
        _restUntil = _now() + RestFor;
        return failed ? Answer.None : Answer.Late;
    }
}
