namespace Nocturne.API.Models.Requests.V4;

/// <summary>A record of a wearable measurement series. A resend of it is recognized by its source and sync identifier together.</summary>
public interface IHealthSampleRequest
{
    string? DataSource { get; }

    string? SyncIdentifier { get; }
}
