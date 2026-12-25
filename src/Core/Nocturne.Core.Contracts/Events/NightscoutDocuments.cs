namespace Nocturne.Core.Contracts.Events;

/// <summary>
/// Whether the documents under way were read from a Nightscout site, by the connector's pull
/// (<see cref="NightscoutPull"/>) or by an import (<see cref="NightscoutImport"/>), rather than uploaded.
/// </summary>
/// <remarks>
/// Such a document may be the copy of a record write-back sent there, and may be read after a newer one: the order of a
/// read says nothing of the order the documents were written in, as the order of uploads does.
/// </remarks>
public static class NightscoutDocuments
{
    public static bool AreUnderWay => NightscoutPull.IsUnderWay || NightscoutImport.IsUnderWay;
}
