using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Connectors;

/// <summary>Lifecycle state of a connector cursor reset job.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectorResetJobState
{
    /// <summary>Created and queued, not yet started.</summary>
    Pending,
    /// <summary>Actively re-pulling connectors.</summary>
    Running,
    /// <summary>Every connector has been processed successfully.</summary>
    Completed,
    /// <summary>At least one connector failed, or an unrecoverable error prevented the job from completing.</summary>
    Failed,
    /// <summary>The job was cancelled before completing.</summary>
    Cancelled,
    /// <summary>The API stopped while the job was running and the job was not resumed; the work did not complete and must be re-run.</summary>
    Interrupted,
}

/// <summary>
/// The one definition of which <see cref="ConnectorResetJobState"/> values mean a job is in flight.
/// </summary>
public static class ConnectorResetJobStates
{
    /// <summary>The error message of a job that ends as <see cref="ConnectorResetJobState.Interrupted"/>.</summary>
    public const string InterruptedMessage =
        "The API restarted while this job was running; re-run it to finish the work.";

    /// <summary>The live states, by name as persisted in the reset job record.</summary>
    public static IReadOnlyList<string> LiveNames { get; } =
        Enum.GetValues<ConnectorResetJobState>().Where(IsLive).Select(s => s.ToString()).ToArray();

    /// <summary>Whether a job in this state is pending or running, so can still be cancelled or interrupted.</summary>
    public static bool IsLive(this ConnectorResetJobState state) =>
        state is ConnectorResetJobState.Pending or ConnectorResetJobState.Running;
}
