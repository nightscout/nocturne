using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>Names who wrote a note.</summary>
public interface INoteAuthors
{
    /// <summary>
    /// Fills <see cref="Note.Author"/>: the member who wrote it, else the <c>enteredBy</c> or the name of the app that
    /// an app sent with it.
    /// </summary>
    Task NameAsync(IReadOnlyCollection<Note> notes, CancellationToken ct);
}

/// <inheritdoc cref="INoteAuthors"/>
internal sealed class NoteAuthors(
    ITenantMembershipRepository members, ISubjectRepository subjects, ITenantAccessor tenant) : INoteAuthors
{
    /// <inheritdoc />
    public async Task NameAsync(IReadOnlyCollection<Note> notes, CancellationToken ct)
    {
        var names = await PeopleNames.OfAsync(
            members, subjects, tenant.TenantId, [.. notes.Select(n => n.CreatedBySubjectId).OfType<Guid>().Distinct()], ct);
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
