using FluentValidation;

namespace Nocturne.API.Models.Requests.V4;

/// <summary>
/// A create request whose sender can choose the id of the record. A sender that lost the answer to a create cannot
/// know whether the record is stored: when it sends the create again with the same id, the stored record is updated
/// and no second one is made. Unlike a sync key, the id needs no data source, so a record a person entered in a form
/// stays one of theirs.
/// </summary>
public interface IIdentifiedCreateRequest
{
    /// <summary>The id to store the record under. The server makes one when it is omitted.</summary>
    Guid? Id { get; }
}

/// <summary>The validation rule of <see cref="IIdentifiedCreateRequest"/>.</summary>
public static class IdentifiedCreateRules
{
    public static IRuleBuilderOptions<T, Guid?> ChosenRecordId<T>(this IRuleBuilder<T, Guid?> rule) =>
        rule.Must(id => id != Guid.Empty).WithMessage("Id must be a non-empty GUID when supplied.");
}
