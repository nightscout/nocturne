using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// The glucose units one person reads on the current site: their own saved display units, else the
/// site's (<see cref="ITenantGlucoseUnits"/>), as their session shows glucose to them.
/// </summary>
public class SubjectGlucoseUnits(ISubjectRepository subjects, ITenantGlucoseUnits tenantUnits)
{
    /// <summary>"mg/dl" or "mmol", as <see cref="GlucoseUnitDefaults"/> spells them. The site's for no subject.</summary>
    public async Task<string> ResolveAsync(Guid? subjectId, CancellationToken ct = default)
    {
        var preferences = subjectId is { } id ? (await subjects.GetAsync(id, ct))?.Preferences : null;
        return UserDisplayPreferences.Deserialize(preferences).GlucoseUnits ?? await tenantUnits.ResolveAsync(ct);
    }

    public async Task<bool> UsesMmolAsync(Guid? subjectId, CancellationToken ct = default) =>
        GlucoseUnits.Parse(await ResolveAsync(subjectId, ct)) == GlucoseUnit.Mmol;
}
