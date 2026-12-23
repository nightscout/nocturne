namespace Nocturne.API.Services.Identity;

/// <summary>
/// A team write (<see cref="TeamReasonWrites"/>) found a new staff member under its locks on every attempt and
/// gave up, having written nothing. The same write may succeed later. It derives from <see cref="Exception"/>
/// alone, so a catch of a framework exception never takes it by accident.
/// </summary>
/// <param name="write">What the write is called in the log.</param>
/// <param name="attempts">How many times it ran.</param>
public sealed class TeamWriteContendedException(string write, int attempts)
    : Exception($"The {write} found a new staff member under its locks on each of {attempts} attempts.");
