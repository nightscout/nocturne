using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Profiles;

/// <summary>
/// When a profile write's remote-control fields count as written, which a <see cref="Core.Models.V4.RemoteControlRegistration"/>
/// is compared with (<see cref="ProfileUploaderFields.RemoteControlWrittenAtKey"/>): whichever was written last is served.
/// </summary>
public enum RemoteControlStamp
{
    /// <summary>When the server received them: the uploader sent them itself (v1, v3 and socket uploads).</summary>
    Received,

    /// <summary>
    /// When the document was last written where it came from (<see cref="Profile.SrvModified"/>, else its
    /// <c>mills</c>, <c>startDate</c> or <c>created_at</c>), and no later than now: a connector's copy of a document
    /// another server stored, which can predate a registration made here since. A document with no time is not stamped.
    /// </summary>
    DocumentTime,

    /// <summary>Not stamped, so older than any registration: history imported in bulk (<see cref="V4.WriteOrigin.Backfill"/>).</summary>
    None,
}
