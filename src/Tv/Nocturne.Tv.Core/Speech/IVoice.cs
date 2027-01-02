namespace Nocturne.Tv.Core.Speech;

public enum VoiceState
{
    /// <summary>It cannot speak now: it is not there yet, or it failed.</summary>
    NotReady,
    Ready,

    /// <summary>It can speak, but the last text did not reach its end: something else on the TV spoke.</summary>
    CutOff,
    Speaking,
}

/// <summary>What speaks. It gets one text at a time.</summary>
public interface IVoice
{
    VoiceState State { get; }

    /// <summary>Begins to say something. False when it could not.</summary>
    bool Say(string text);

    /// <summary>Ends what is being said.</summary>
    void Stop();
}
