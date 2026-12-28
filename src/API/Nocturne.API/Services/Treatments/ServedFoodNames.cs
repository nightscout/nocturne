using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Tells v1 and v3 clients of the treatments whose food name a write changes and nothing else of them. A treatment is
/// served with the names of the foods its carbs' lines name, so a write of a food changes it without writing the carbs.
/// </summary>
public sealed class ServedFoodNames(ITreatmentFoodRepository lines, ITreatmentService treatments, TimeProvider time)
{
    /// <summary>
    /// How far back a write of a food is told of. A food can be named by years of carb entries, and a client that follows
    /// the site live shows the recent ones.
    /// </summary>
    internal static readonly TimeSpan Window = TimeSpan.FromHours(48);

    /// <summary>Runs <paramref name="write"/>, which writes foods of the catalog, or the lines that name one.</summary>
    public Task<T> AnnouncingFoodsAsync<T>(Func<Task<T>> write, CancellationToken ct) =>
        treatments.AnnouncingRowsAsync(
            typeof(CarbIntake), () => lines.GetCarbIntakesWithFoodAsync(time.GetUtcNow().UtcDateTime - Window, ct),
            write, cancellationToken: ct);

    /// <summary>Runs <paramref name="write"/>, which writes the food lines of the carbs <paramref name="carbIntakeId"/>.</summary>
    public Task AnnouncingLinesAsync(Guid carbIntakeId, Func<Task> write, CancellationToken ct) =>
        treatments.AnnouncingRowsAsync(
            typeof(CarbIntake),
            () => Task.FromResult<IReadOnlyCollection<Guid>>([carbIntakeId]),
            async () =>
            {
                await write();
                return true;
            },
            cancellationToken: ct);
}
