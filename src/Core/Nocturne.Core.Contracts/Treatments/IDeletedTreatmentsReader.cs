using System.Text.Json.Serialization;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Treatments;

/// <summary>Who deleted a record, for the person who may restore it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TreatmentDeleter>))]
public enum TreatmentDeleter
{
    /// <summary>The audit log does not tell, for example because its rows are older than it keeps.</summary>
    Unknown,

    /// <summary>A person who was signed in.</summary>
    Person,

    /// <summary>An app or an uploader, by a credential of its own.</summary>
    App,
}

/// <summary>A deleted treatment record. The property of its <see cref="Kind"/> holds what was stored.</summary>
public sealed record DeletedTreatment
{
    public required TreatmentRecordKind Kind { get; init; }

    /// <summary>The id the restore route of the record's kind takes.</summary>
    public required Guid Id { get; init; }

    public required DateTime DeletedAt { get; init; }

    public TreatmentDeleter DeletedBy { get; init; }

    /// <summary>The name of the person or the app, when it is known.</summary>
    public string? DeletedByName { get; init; }

    /// <summary>The person's subject, for a caller that names people as the tenant does.</summary>
    [JsonIgnore]
    public Guid? DeletedBySubjectId { get; init; }

    public Bolus? Bolus { get; init; }
    public CarbIntake? Carbs { get; init; }
    public BGCheck? BgCheck { get; init; }
    public Note? Note { get; init; }
    public DeviceEvent? DeviceEvent { get; init; }
    public BasalInjection? BasalInjection { get; init; }
    public TempBasal? TempBasal { get; init; }

    /// <summary>An override or a temporary target.</summary>
    public StateSpan? Span { get; init; }
}

/// <summary>Reads the treatment records that people and apps deleted.</summary>
public interface IDeletedTreatmentsReader
{
    /// <summary>
    /// The latest <paramref name="limit"/> deletes of <paramref name="kinds"/>, latest first. A record that
    /// Nocturne or a connector removed is left out, as is one an app invalidated, which is stored as such a removal.
    /// So are the copies deleted together with a listed record.
    /// </summary>
    Task<IReadOnlyList<DeletedTreatment>> GetLatestAsync(
        IReadOnlyCollection<TreatmentRecordKind> kinds, int limit, CancellationToken ct = default);
}
