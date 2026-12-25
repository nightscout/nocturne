using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Identity;

/// <summary>Names who wrote a note.</summary>
public interface INoteAuthors
{
    /// <summary>
    /// Fills <see cref="Note.Author"/>: the member who wrote it, else the <c>enteredBy</c> or the name of the app that
    /// an app sent with it. Only a signed-in person is told of a member; an app, a guest link and a share are not.
    /// </summary>
    Task NameAsync(IReadOnlyCollection<Note> notes, CancellationToken ct);
}

/// <inheritdoc cref="INoteAuthors"/>
internal sealed class NoteAuthors(
    ITenantMembershipRepository members, ISubjectRepository subjects, ITenantAccessor tenant, IAuditContext reader) : INoteAuthors
{
    /// <inheritdoc />
    public async Task NameAsync(IReadOnlyCollection<Note> notes, CancellationToken ct)
    {
        Guid[] writers = reader.IsPerson() ? [.. notes.Select(n => n.CreatedBySubjectId).OfType<Guid>().Distinct()] : [];
        var names = await PeopleNames.OfAsync(members, subjects, tenant.TenantId, writers, ct);
        foreach (var note in notes)
        {
            string?[] sent =
            [
                note.CreatedBySubjectId is { } writer ? names.GetValueOrDefault(writer) : null,
                KeptField.String(note.AdditionalProperties, UploadedAppFields.EnteredByKey),
                note.App,
            ];
            note.Author = sent.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
        }
    }
}
