namespace Nocturne.Core.Models;

/// <summary>A stored treatment record's legacy id, with the event time it starts at.</summary>
/// <param name="Running">For a state span, whether it has no end yet.</param>
/// <param name="Trio">Whether Trio can replace this override under a new id at the same start.</param>
/// <param name="End">The stored end, to avoid rewriting an unchanged finite override.</param>
public sealed record StoredTreatmentKey(
    string LegacyId, DateTime At, bool Running = false, bool Trio = false, DateTime? End = null);
