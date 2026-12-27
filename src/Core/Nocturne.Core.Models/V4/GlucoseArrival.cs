namespace Nocturne.Core.Models.V4;

/// <summary>
/// A stored copy of a reading with the time Nocturne first stored it. <paramref name="IsCanonical"/> is whether it is
/// the copy shown: not a duplicate, nor of a stream that lost its bucket (<see cref="CanonicalGlucoseStream"/>).
/// </summary>
public sealed record GlucoseArrival(
    GlucoseStreamReading Reading, DateTime ArrivedAt, Guid? PatientDeviceId, bool IsCanonical);

/// <summary>
/// The connection a reading came by, and when that connection first delivered one. A reading dated before that is
/// imported history; null when nothing is known of it.
/// </summary>
public readonly record struct GlucoseConnection(string Key, DateTime? FirstArrival)
{
    public bool Imported(DateTime timestamp) => FirstArrival is { } first && timestamp < first;
}
