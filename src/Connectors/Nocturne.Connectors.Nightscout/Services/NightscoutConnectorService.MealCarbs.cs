using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>The most documents a find of one treatment by an id asks for: the copies one id can have.</summary>
    private const int CopiesPerId = 10;

    /// <summary>
    ///     How long the finds of one meal's carbs by id may take together. Nightscout indexes none of the fields but
    ///     <c>_id</c>, and the finds have no other bound, so on a long history they can be slow. They decide nothing
    ///     when they fail, so they must not use up the time the sync has for what follows.
    /// </summary>
    private static readonly TimeSpan FindTimeLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     The time the finds by id of one sync have together. A batch is written only after each of its meals has an
    ///     answer, so without a bound for all of them one batch of such meals could outlast every sync.
    /// </summary>
    private sealed class FindAllowance(ILogger logger, string source) : IDisposable
    {
        private int _mealsNotSearchedFor;

        public TimeSpan Left { get; private set; } = TimeSpan.FromSeconds(30);

        public void Spend(TimeSpan time) => Left -= time;

        public void SkipMeal() => _mealsNotSearchedFor++;

        public void Dispose()
        {
            if (_mealsNotSearchedFor > 0)
                logger.LogWarning(
                    "[{ConnectorSource}] Finds by id used all the time they have in a sync. The carbs of {Meals} meals were not searched for; the read by time found none",
                    source, _mealsNotSearchedFor);
        }
    }

    /// <summary>What the source served of one stored record.</summary>
    private enum Holding
    {
        /// <summary>No document of it.</summary>
        None,

        /// <summary>Only documents marked invalid or without what the record has.</summary>
        Gone,

        /// <summary>
        ///     A valid document with carbs, with some that could not be read, or with the fat or protein of a record
        ///     without carbs, or one that may be it.
        /// </summary>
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
    private async Task<bool> ServesMealCarbsAsync(
        StoredMealCarbs carbs, FindAllowance allowance, CancellationToken cancellationToken)
    {
        Holding holding;
        try
        {
            (holding, var answered) = await ReadCarbsAroundAsync(carbs, carbs.At, cancellationToken);
            if (!answered)
                (holding, answered) = await ReadCarbsAroundAsync(
                    carbs, TreatmentTime(carbs.Meal) ?? carbs.Meal.Mills.ToUtcDateTime(), cancellationToken);
            if (!answered)
                throw new MealCarbsUnansweredException(
                    FetchFailed("ReadMealCarbs", "Nightscout served no treatments around a meal it had just served"),
                    sourceResponded: true);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            throw new MealCarbsUnansweredException(ex, sourceResponded: false);
        }

        return holding switch
        {
            Holding.Held => true,
            Holding.Gone => false,
            _ => await FindMovedCarbsAsync(carbs, allowance, cancellationToken),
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
    ///     shapes of id a find takes, so one that fails decides nothing. Each is tried once, and the first that fails
    ///     ends them. With <paramref name="allowance"/> used up none is sent, which decides nothing either.
    /// </summary>
    private async Task<bool> FindMovedCarbsAsync(
        StoredMealCarbs carbs, FindAllowance allowance, CancellationToken cancellationToken)
    {
        if (allowance.Left <= TimeSpan.Zero)
        {
            allowance.SkipMeal();
            return false;
        }

        var id = carbs.LegacyId;
        var objectId = MongoObjectId.IsObjectIdAnyCase(id) ? id : MongoObjectId.Coerce(id)!;
        string[] finds =
        [
            FindAny("_id", [objectId]),
            FindAny("id", LegacyIdCase.UpstreamForms(id)),
            FindAny("identifier", [.. LegacyIdCase.UpstreamForms(id).Append(objectId).Distinct(StringComparer.Ordinal)]),
        ];
        var started = Clock.GetTimestamp();
        using var limit = new CancellationTokenSource(
            allowance.Left < FindTimeLimit ? allowance.Left : FindTimeLimit, Clock);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            foreach (var find in finds)
            {
                var served = await FetchDocumentsAsync<Treatment>(
                    BuildCreatedAtUrl("treatments", DateTime.UnixEpoch, null, CopiesPerId) + find,
                    "FindMealCarbs", limited.Token, maxAttempts: 1);
                if (HoldingOf(served, carbs) is not Holding.None and var holding)
                    return holding is Holding.Held;
            }
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            _logger.LogWarning(
                "[{ConnectorSource}] A find of a meal's carbs by id failed; the read by time found none", ConnectorSource);
        }
        finally
        {
            allowance.Spend(Clock.GetElapsedTime(started));
        }

        return false;
    }

    /// <summary>
    ///     What <paramref name="served"/> holds of the carbs. Each document is matched by its own ids, since a source
    ///     can ignore a filter it does not know. Fat or protein alone counts only for a record without carbs: one with
    ///     carbs was edited into it, and would keep carbs the source no longer has.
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
            .Select(t => t.IsValid != false
                && (t.Carbs > 0 || t.UnreadDoses.HasFlag(UnreadDoses.Carbs)
                    || (!carbs.HasCarbs && (t.Fat > 0 || t.Protein > 0)))
                ? Holding.Held
                : Holding.Gone)
            .Aggregate(Holding.None, Stronger);
    }

    private static Holding Stronger(Holding one, Holding other) => one > other ? one : other;
}
