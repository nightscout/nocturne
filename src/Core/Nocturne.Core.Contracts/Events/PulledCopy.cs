namespace Nocturne.Core.Contracts.Events;

/// <summary>What a document the Nightscout connector pulled is to the stored record it names.</summary>
public enum PulledCopy
{
    /// <summary>Write-back never sent the record, or the document names none: the upstream's own.</summary>
    Unsent,

    /// <summary>The document write-back sent, which is never written back onto its record.</summary>
    Echo,

    /// <summary>A change made upstream since write-back sent the record, which is applied.</summary>
    UpstreamEdit,
}
