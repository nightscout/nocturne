namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>What the repositories of the records a person can edit share.</summary>
public interface IPersonEditedRepository
{
    /// <summary>
    /// An estimate of the newest time <paramref name="source"/> gave, from the records of it a person moved, or null
    /// when there are none. It is the earliest of their times, each taken no later than when Nocturne stored the
    /// record. The source's own time can be earlier, so a record between the two can be missed.
    /// </summary>
    Task<DateTime?> GetMovedResumePointAsync(string source, CancellationToken ct = default);
}
