namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A row that keeps the app its uploader named, beside the additional properties that hold the rest of
/// what the uploader said of itself (<see cref="Core.Models.UploadedAppFields"/>).
/// </summary>
public interface IUploadedByApp : ISourcedEntity
{
    /// <summary>Application that uploaded this record.</summary>
    string? App { get; }

    /// <summary>The fields with no column of their own, as JSON.</summary>
    string? AdditionalPropertiesJson { get; }
}
