namespace Nocturne.API.Models.Requests.V4;

/// <summary>Request body for a fluid intake record on the V4 API.</summary>
/// <seealso cref="Nocturne.API.Controllers.V4.Health.FluidIntakeController"/>
public class UpsertFluidIntakeRequest : IHealthSampleRequest
{
    /// <summary>When the drink was taken.</summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>UTC offset in minutes at the time of the drink, for local-time display.</summary>
    public int? UtcOffset { get; set; }

    /// <summary>The volume taken in, in millilitres.</summary>
    public required decimal VolumeMl { get; set; }

    /// <summary>Identifier of the device that recorded the drink.</summary>
    public string? Device { get; set; }

    /// <summary>Name of the application that submitted this record.</summary>
    public string? App { get; set; }

    /// <summary>Upstream data source identifier; paired with <see cref="SyncIdentifier"/> for dedup.</summary>
    public string? DataSource { get; set; }

    /// <summary>
    /// Stable per-source identifier. With <see cref="DataSource"/>, re-uploading the same drink updates
    /// the stored record rather than adding a second.
    /// </summary>
    public string? SyncIdentifier { get; set; }
}
