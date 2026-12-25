namespace Nocturne.Core.Constants;

/// <summary>When a loop that uploads no newer cycle counts as late.</summary>
public static class LoopConstants
{
    /// <summary>From this age of its newest cycle a loop is late.</summary>
    public const int LateAfterMinutes = 30;

    /// <summary>From this age of its newest cycle a loop is urgently late.</summary>
    public const int UrgentAfterMinutes = 60;
}
