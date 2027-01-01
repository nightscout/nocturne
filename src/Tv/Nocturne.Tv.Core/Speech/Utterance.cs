namespace Nocturne.Tv.Core.Speech;

/// <summary>Something to read aloud.</summary>
/// <param name="Text">What to say.</param>
/// <param name="Interrupts">Whether it takes the place of what is being said, and does not wait for it.</param>
public sealed record Utterance(string Text, bool Interrupts);
