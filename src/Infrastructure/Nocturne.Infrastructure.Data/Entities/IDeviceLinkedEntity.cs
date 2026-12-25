namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>An entity of a record that says which row of the <c>devices</c> table it came from.</summary>
public interface IDeviceLinkedEntity
{
    /// <summary>The pump or uploader the record came from, found by its serial; null while unknown.</summary>
    Guid? DeviceId { get; set; }
}
