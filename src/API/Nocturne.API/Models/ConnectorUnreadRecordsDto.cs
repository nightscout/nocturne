using Nocturne.Connectors.Core.Models;

namespace Nocturne.API.Models;

/// <summary>
/// The records a connector could not read and no person dismissed, by the kinds a
/// <see cref="SyncResult"/> counts.
/// </summary>
public class ConnectorUnreadRecordsDto
{
    /// <summary><see cref="SyncResult.ItemsUnreadable"/>.</summary>
    public int Records { get; set; }

    /// <summary><see cref="SyncResult.DosesUnreadable"/>.</summary>
    public int Doses { get; set; }

    /// <summary>The time of the newest of <see cref="Doses"/>, or null when none has a known one.</summary>
    public DateTime? NewestDoseAt { get; set; }

    /// <summary><see cref="SyncResult.UnreadableBasalPrograms"/>.</summary>
    public List<UnreadableBasalProgram> BasalPrograms { get; set; } = [];

    /// <summary>
    /// When a sync first left out the newest of these. A dismissal names it, so it ends no record its reader has not
    /// seen.
    /// </summary>
    public DateTime Through { get; set; }
}

/// <summary>Dismisses the note on what a connector could not read.</summary>
public class DismissUnreadRecordsRequest
{
    /// <summary><see cref="ConnectorUnreadRecordsDto.Through"/> of the note.</summary>
    public DateTimeOffset Through { get; set; }
}
