using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.NocturneRemote;

/// <summary>
///     Prepares remote records for import. A V4 record's source Id becomes its LegacyId and the Id is
///     cleared, so the publish stamps a local one; a sleep session is keyed as the activity write keys
///     it.
/// </summary>
public static class ImportHelper
{
    /// <summary>
    ///     Prepares a collection of V4 records for import into the local instance.
    /// </summary>
    public static List<T> PrepareForImport<T>(IEnumerable<T> records) where T : IV4Record
    {
        var list = records.ToList();
        foreach (var record in list)
        {
            record.LegacyId = record.Id.ToString();
            record.Id = Guid.Empty;
        }

        return list;
    }

    /// <summary>
    ///     Keys remote sleep sessions as the activity write keys the same sessions
    ///     (<see cref="ActivityRouting.KeySleepSession"/>), so a session an earlier activity sync stored
    ///     is replaced in place.
    /// </summary>
    public static List<SleepSession> PrepareSleepForImport(IEnumerable<SleepSession> sessions)
    {
        var list = sessions.ToList();
        foreach (var session in list)
            ActivityRouting.KeySleepSession(session, ActivityRouting.SleepActivityId(session));

        return list;
    }
}
