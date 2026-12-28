namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>The entity of an <see cref="Core.Models.V4.IPatientDeviceLinked"/> record.</summary>
public interface IPatientDeviceLinkedEntity
{
    /// <summary>The patient device the record came from; null while unattributed.</summary>
    Guid? PatientDeviceId { get; set; }
}
