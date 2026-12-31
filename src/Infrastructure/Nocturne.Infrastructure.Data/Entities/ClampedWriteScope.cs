using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Marks the writes under way as those of a history-clamped writer whose job runs in a scope that reads as no one, so a
/// span or profile activation they reopen into the window is marked as it is in the writer's own scope (<see cref="WithheldSpanSources"/>).
/// Ambient, since the job's contexts have no clamp to read it from.
/// </summary>
public static class ClampedWriteScope
{
    private static readonly AsyncLocal<bool> Current = new();

    internal static bool IsOpen => Current.Value;

    public static IDisposable Open()
    {
        var prior = Current.Value;
        Current.Value = true;
        return new Closer(prior);
    }

    private sealed class Closer(bool prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
