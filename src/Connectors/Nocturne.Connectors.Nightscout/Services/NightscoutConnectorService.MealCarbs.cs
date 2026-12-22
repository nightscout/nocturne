using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>The most documents a find of one treatment by an id asks for: the copies one id can have.</summary>
    private const int CopiesPerId = 10;

    /// <summary>What the source served of one stored record.</summary>
    private enum Holding
    {
        /// <summary>No document of it.</summary>
        None,

        /// <summary>Only documents marked invalid.</summary>
        Invalid,

        /// <summary>A valid document, or one that could not be read and may be it.</summary>
        Held,
    }

    /// <summary>
    ///     Whether the source still holds <paramref name="carbs"/>. The read around their stored time decides: it is
    ///     the read the crawl makes, so it works for every shape of id and on every release. Finds by id
    ///     (<see cref="FindMovedCarbsAsync"/>) only add carbs that moved further than it reaches.
    /// </summary>
    /// <remarks>
    ///     A read that serves nothing is not yet an answer. The source has just served the meal, so a read around the
    ///     meal's time must serve something: when it does, there is nothing at the carbs' time.
    /// </remarks>
    /// <exception cref="MealCarbsUnansweredException">The read by time failed, or served nothing at the meal's time.</exception>
    private async Task<bool> ServesMealCarbsAsync(StoredMealCarbs carbs, CancellationToken cancellationToken)
    {
        Holding holding;
        try
        {
            (holding, var answered) = await ReadCarbsAroundAsync(carbs, carbs.At, cancellationToken);
            if (!answered)
                (holding, answered) = await ReadCarbsAroundAsync(
                    carbs, TreatmentTime(carbs.Meal) ?? carbs.Meal.Mills.ToUtcDateTime(), cancellationToken);
            if (!answered)
                throw FetchFailed("ReadMealCarbs", "Nightscout served no treatments around a meal it had just served");
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            throw new MealCarbsUnansweredException(ex);
        }

        return holding switch
        {
            Holding.Held => true,
            Holding.Invalid => false,
            _ => await FindMovedCarbsAsync(carbs, cancellationToken),
        };
    }

    /// <returns>
    ///     What the treatments around <paramref name="at"/> hold of the carbs, and whether the source served any. A
    ///     page of which nothing could be read ends the read, so what lies below it is unknown and counts as held.
    /// </returns>
    private async Task<(Holding Holding, bool Answered)> ReadCarbsAroundAsync(
        StoredMealCarbs carbs, DateTime at, CancellationToken cancellationToken)
    {
        var holding = Holding.None;
        var answered = false;
        var pages = FetchCreatedAtPagesAsync<Treatment>(
            at - ReconcileReadMargin, at + ReconcileReadMargin, "treatments", t => t.CreatedAt,
            "ReadMealCarbs", cancellationToken,
            served =>
            {
                answered |= served.Any;
                holding = Stronger(holding, served.NoneRead ? Holding.Held : HoldingOf(served, carbs));
            });
        await foreach (var _ in pages)
        {
        }

        return (holding, answered);
    }

    /// <summary>
    ///     Whether a find by an id write-back sends the carbs under serves them at any time. Releases differ in the
    ///     shapes of id a find takes, so one that fails decides nothing.
    /// </summary>
    private async Task<bool> FindMovedCarbsAsync(StoredMealCarbs carbs, CancellationToken cancellationToken)
    {
        var id = carbs.LegacyId;
        var objectId = MongoObjectId.IsObjectIdAnyCase(id) ? id : MongoObjectId.Coerce(id)!;
        string[] finds =
        [
            FindAny("_id", [objectId]),
            FindAny("id", LegacyIdCase.UpstreamForms(id)),
            FindAny("identifier", [.. LegacyIdCase.UpstreamForms(id).Append(objectId).Distinct(StringComparer.Ordinal)]),
        ];
        var failed = 0;
        foreach (var find in finds)
        {
            try
            {
                var served = await FetchDocumentsAsync<Treatment>(
                    BuildCreatedAtUrl("treatments", DateTime.UnixEpoch, null, CopiesPerId) + find,
                    "FindMealCarbs", cancellationToken);
                if (HoldingOf(served, carbs) is not Holding.None and var holding)
                    return holding is Holding.Held;
            }
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
            {
                failed++;
            }
        }

        if (failed > 0)
            _logger.LogWarning(
                "[{ConnectorSource}] {Failed} of {Finds} finds of a meal's carbs by id failed; the read by time found none",
                ConnectorSource, failed, finds.Length);
        return false;
    }

    /// <summary>
    ///     What <paramref name="served"/> holds of the carbs. Each document is matched by its own ids, since a source
    ///     can ignore a filter it does not know.
    /// </summary>
    private static Holding HoldingOf(Served<Treatment> served, StoredMealCarbs carbs)
    {
        string[] keys = [carbs.LegacyId, carbs.RecordId.ToString()];
        if (served.Unreadable.Any(document => keys.Any(key => MayBe(document, key))))
            return Holding.Held;

        return served.Documents
            .Where(t => keys.Any(key => Names(t, key)
                || string.Equals(t.Id, key, StringComparison.OrdinalIgnoreCase)
                || t.Id == MongoObjectId.Coerce(key)))
            .Select(t => t.IsValid == false ? Holding.Invalid : Holding.Held)
            .Aggregate(Holding.None, Stronger);
    }

    private static Holding Stronger(Holding one, Holding other) => one > other ? one : other;
}
