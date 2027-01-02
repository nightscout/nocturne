namespace Nocturne.Tv.Core.Speech;

/// <summary>What became of the last text.</summary>
public enum TextState
{
    Speaking,

    /// <summary>It was said, as far as the TV tells.</summary>
    Said,

    /// <summary>It did not reach its end: something else on the TV spoke.</summary>
    CutOff,

    /// <summary>The TV did not take it, or could not say it.</summary>
    Failed,
}

/// <summary>What speaks. It gets one text at a time.</summary>
public interface IVoice
{
    /// <summary>Whether it can be given a text now.</summary>
    bool IsReady { get; }

    TextState Text { get; }

    /// <summary>Begins to say something in place of what it says. False when it could not.</summary>
    bool Say(string text);

    /// <summary>Ends what is being said.</summary>
    void Stop();
}
