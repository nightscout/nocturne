namespace Nocturne.API.Services.Treatments;

/// <summary>Whether a treatment write is an upload or an edit of a stored treatment by its id.</summary>
/// <remarks>
/// It also decides which record an id reaches where two sources report one dose and reads show the record of one under
/// the id of the other. An edit is of what the client saw, the record shown. An upload is an app's own report, so it
/// reaches the record the id names, and so does any write with <c>isValid: false</c>, by which an app takes its report back.
/// </remarks>
internal enum TreatmentWriteMode
{
    /// <summary>
    /// An uploader sending a record: it claims a stored treatment that names no source or an import label
    /// (<see cref="Infrastructure.Data.Extensions.StoredDataSourceExtensions"/>).
    /// </summary>
    Upload,

    /// <summary>An edit by id (a PUT, a socket update): no part of the stored treatment is claimed.</summary>
    Edit,

    /// <summary>
    /// An edit of only the fields it names (a PATCH). It is handed all that was uploaded with the treatment, since the
    /// client may have read only the dose of an exercise.
    /// </summary>
    Patch,
}
