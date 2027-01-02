using Tizen.Multimedia;

namespace Nocturne.Tv;

/// <summary>
/// Two rising notes, played twice. They are written straight to the mixer: a media player would take over
/// the sound of what is playing, and can stop it.
/// </summary>
internal static class AlertSound
{
    private const int Rate = 48_000;

    private static readonly byte[] Samples = Make();

    public static TimeSpan Length { get; } = TimeSpan.FromSeconds(Samples.Length / 2.0 / Rate);

    /// <summary>Plays it to the end. Throws when the TV plays no sound.</summary>
    public static void Play()
    {
        using var playback = new AudioPlayback(Rate, AudioChannel.Mono, AudioSampleType.S16Le);
        playback.Prepare();
        for (var at = 0; at < Samples.Length;)
        {
            var part = new byte[Math.Min(playback.GetBufferSize(), Samples.Length - at)];
            Buffer.BlockCopy(Samples, at, part, 0, part.Length);
            playback.Write(part);
            at += part.Length;
        }

        playback.Drain();
        playback.Unprepare();
    }

    private static byte[] Make()
    {
        (double Hertz, double Seconds)[] notes = [(740, 0.18), (988, 0.32), (0, 0.25), (740, 0.18), (988, 0.32), (0, 0.1)];
        var samples = new List<byte>();
        foreach (var (hertz, seconds) in notes)
        {
            var count = (int)(seconds * Rate);
            for (var i = 0; i < count; i++)
            {
                // Eased in and out, because a note that starts or ends at once clicks.
                var ease = Math.Min(1, Math.Min(i, count - i) / (0.02 * Rate));
                var value = (short)(Math.Sin(2 * Math.PI * hertz * i / Rate) * ease * 0.5 * short.MaxValue);
                samples.Add((byte)value);
                samples.Add((byte)(value >> 8));
            }
        }

        return [.. samples];
    }
}
