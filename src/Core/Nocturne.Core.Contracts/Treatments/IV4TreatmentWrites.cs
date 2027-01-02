using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Treatments;

/// <summary>
/// Sends upstream what one V4 action writes to the records v1 and v3 serve as treatments or activities. The repositories report
/// those writes themselves; an action says only what they do not.
/// </summary>
public interface IV4TreatmentWrites
{
    /// <summary>Starts keeping what the scope writes.</summary>
    void Begin();

    /// <summary>
    /// Says an edit moved <paramref name="moved"/> out of the group <paramref name="left"/>, whose meal is then another,
    /// or into its first one. The correlation id alone is no change a repository reports.
    /// </summary>
    void Regrouped(IV4Record moved, Guid? left);

    /// <summary>Says the foods of a carb intake were written, which no repository reports.</summary>
    void FoodsWritten(Guid carbIntakeId);

    /// <summary>Says the site of a device event was written, which no repository reports with its event.</summary>
    void SiteWritten(Guid deviceEventId);

    /// <summary>Ends what <see cref="Begin"/> started and sends what was kept. An upstream that is slow or gone holds it only shortly.</summary>
    Task EndAsync();
}
