namespace Nocturne.API.Services.Treatments;

/// <summary>Whether a treatment write is an upload or an edit of a stored treatment by its id.</summary>
internal enum TreatmentWriteMode
{
    /// <summary>
    /// An uploader sending a record: it claims a stored treatment that names no source or an import label
    /// (<see cref="Infrastructure.Data.Extensions.StoredDataSourceExtensions"/>).
    /// </summary>
    Upload,

    /// <summary>An edit by id (a PUT, a PATCH, a socket update): no part of the stored treatment is claimed.</summary>
    Edit,
}
