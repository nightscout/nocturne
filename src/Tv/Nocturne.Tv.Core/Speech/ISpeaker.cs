namespace Nocturne.Tv.Core.Speech;

public enum SpeakerState
{
    /// <summary>It has to get ready first.</summary>
    New,
    Ready,
    Unavailable,
}

/// <summary>
/// The speech service of the TV. It is another program, so each call can take long, and each can throw.
/// </summary>
public interface ISpeaker
{
    /// <summary>A text was said to its end. The TV does not tell when something else cuts one off.</summary>
    event Action<int>? Ended;

    event Action? Failed;

    SpeakerState State { get; }

    /// <summary>Whether the Voice Guide of the TV is on.</summary>
    bool IsGuideOn { get; }

    /// <summary>Connects to the service, in place of an earlier connection.</summary>
    /// <exception cref="NotSupportedException">This TV has none.</exception>
    void Connect();

    void Prepare();

    /// <summary>Puts a text in the queue of the service, and gives its number.</summary>
    int Add(string text);

    void Play();

    /// <summary>Ends what is being said and empties the queue.</summary>
    void Stop();
}
