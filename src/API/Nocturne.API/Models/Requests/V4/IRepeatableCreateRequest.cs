using FluentValidation;

namespace Nocturne.API.Models.Requests.V4;

/// <summary>
/// A create request that can be sent again when its answer was lost. The sender cannot know then whether the record is
/// stored, so it chooses the id of the record and sends it with each attempt. Unlike a sync key, the id needs no data
/// source, so a record a person entered in a form stays one of theirs.
/// </summary>
/// <remarks>
/// Only a repeat changes a stored record. The first attempt can still arrive after the repeat that corrected it, and
/// must not put the old values back.
/// </remarks>
public interface IRepeatableCreateRequest
{
    /// <summary>The id to store the record under. The server makes one when it is omitted.</summary>
    Guid? RecordId { get; }

    /// <summary>Whether the sender sent a create with this <see cref="RecordId"/> before.</summary>
    bool IsRepeat { get; }
}

/// <summary>The validation rule of <see cref="IRepeatableCreateRequest.RecordId"/>.</summary>
public static class RepeatableCreateRules
{
    public static IRuleBuilderOptions<T, Guid?> ChosenRecordId<T>(this IRuleBuilder<T, Guid?> rule) =>
        rule.Must(id => id != Guid.Empty).WithMessage("RecordId must be a non-empty GUID when supplied.");

    /// <summary><see cref="ChosenRecordId{T}(IRuleBuilder{T, Guid?})"/>, for a type that is also stored by a sync key.</summary>
    public static IRuleBuilderOptions<T, Guid?> ChosenRecordId<T>(this IRuleBuilder<T, Guid?> rule, Func<T, string?> syncIdentifier) =>
        rule.ChosenRecordId()
            .Must((request, id) => id is null || string.IsNullOrEmpty(syncIdentifier(request)))
            .WithMessage("RecordId cannot be combined with SyncIdentifier.");
}
