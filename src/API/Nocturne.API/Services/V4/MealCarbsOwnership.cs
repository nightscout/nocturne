using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Whose the carbs of a meal are. A bolus and carbs of one correlation group are served as one treatment, whoever wrote
/// each, and an upload names the two by the bolus. Carbs stored under the bolus's legacy id are the bolus's and share
/// its fate. Any others are their writer's: an upload of the bolus takes them out only when the uploader wrote them, and
/// does not give them the bolus's id, which would make them the bolus's.
/// </summary>
/// <remarks>
/// A connector, a background job and a signed-in person leave no writer on a row, so what is told of one is its source:
/// carbs with no writer are of the writer of a bolus that has none either and has the same source.
/// </remarks>
internal static class MealCarbsOwnership
{
    /// <summary>Whether the credential of <paramref name="grant"/> wrote <paramref name="carbs"/>; never so for a caller with none.</summary>
    public static bool WasWrittenBy(this StoredCarbIntake carbs, Guid? grant) =>
        grant is not null && carbs.WriterGrantId == grant;

    /// <summary>Whether one writer wrote <paramref name="carbs"/> and one of <paramref name="boluses"/>.</summary>
    public static bool AreOfTheWriterOf(this StoredCarbIntake carbs, IEnumerable<StoredGroupBolus> boluses) =>
        boluses.Any(b => b.WriterGrantId == carbs.WriterGrantId
            && (b.WriterGrantId is not null || b.DataSource == carbs.Record.DataSource));

    /// <summary>
    /// Whether an upload under <paramref name="grant"/> takes out <paramref name="carbs"/> with the bolus they are served
    /// with: <paramref name="ofBolusWriter"/> says whether they are <see cref="AreOfTheWriterOf"/> it, which decides when
    /// the caller or the carbs name no grant.
    /// </summary>
    public static bool GoWithTheirBolus(this StoredCarbIntake carbs, Guid? grant, bool ofBolusWriter) =>
        GoWithTheirBolus(carbs.WriterGrantId, grant, ofBolusWriter);

    /// <summary><see cref="GoWithTheirBolus(StoredCarbIntake, Guid?, bool)"/> for a record <paramref name="writer"/> wrote.</summary>
    public static bool GoWithTheirBolus(Guid? writer, Guid? grant, bool ofBolusWriter) =>
        grant is null || writer is null ? ofBolusWriter : writer == grant;
}
