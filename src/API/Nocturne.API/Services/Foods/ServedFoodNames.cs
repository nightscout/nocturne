using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Foods;

/// <summary>
/// Tells v1 and v3 clients, and an upstream that accepted them, of the treatments whose food name a write changes and
/// nothing else of them. A treatment is served with the names of the foods its carbs' lines name, so a write of a food
/// changes it without writing the carbs.
/// </summary>
public sealed class ServedFoodNames(ITreatmentFoodRepository lines, ITreatmentService treatments, TimeProvider time)
{
    /// <summary>
    /// How far back a write of a food is told of and sent upstream. A food can be named by years of carb entries, and a
    /// client that follows the site live shows the recent ones. Upstream keeps the old name on the others.
    /// </summary>
    internal static readonly TimeSpan Window = TimeSpan.FromHours(48);

    /// <summary>Runs <paramref name="write"/>, which writes foods of the catalog, or the lines that name one.</summary>
    public Task<T> AnnouncingFoodsAsync<T>(Func<Task<T>> write, CancellationToken ct) =>
        treatments.AnnouncingFoodsAsync(
            () => lines.GetCarbIntakesWithFoodAsync(time.GetUtcNow().UtcDateTime - Window, ct), write, ct);

    /// <summary>
    /// Runs <paramref name="write"/>, with which a connector deletes the carbs <paramref name="replaced"/> and gives their
    /// food lines to the stored <paramref name="successors"/>. Clients were told of those without the lines.
    /// </summary>
    /// <remarks>
    /// Only what a sync is told of (<see cref="CurrentTreatments"/>) is told of here, and sent upstream: a clean-up of a
    /// source can go through years of carbs.
    /// </remarks>
    public async Task<T> AnnouncingHandOverAsync<T>(
        IReadOnlyCollection<CarbIntake> replaced, IReadOnlyCollection<CarbIntake> successors, Func<Task<T>> write, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        bool IsCurrent(CarbIntake carbs) => CurrentTreatments.Holds(carbs, now);
        if (!successors.Any(IsCurrent) || (await lines.GetByCarbIntakeIdsAsync(replaced.Select(carbs => carbs.Id), ct)).Count == 0)
            return await write();

        Guid[] told = [.. replaced.Concat(successors).Where(IsCurrent).Select(carbs => carbs.Id)];
        return await treatments.AnnouncingFoodsAsync(() => Task.FromResult<IReadOnlyCollection<Guid>>(told), write, ct);
    }

    /// <summary>
    /// Runs <paramref name="write"/>, which writes the food line <paramref name="lineId"/> of the carbs
    /// <paramref name="carbIntakeId"/>, and takes it from the carbs that had it.
    /// </summary>
    public Task AnnouncingLineAsync(Guid carbIntakeId, Guid lineId, Func<Task> write, CancellationToken ct) =>
        treatments.AnnouncingFoodsAsync(
            async () => await lines.GetCarbIntakeOfLineAsync(lineId, ct) is { } had ? [carbIntakeId, had] : [carbIntakeId],
            async () =>
            {
                await write();
                return true;
            },
            ct);
}
