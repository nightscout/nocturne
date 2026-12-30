using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// The 12-hour or 24-hour clock one person reads on the current site: their own saved choice, else the owner's.
/// </summary>
public class SubjectTimeFormat(
    ISubjectRepository subjects, ITenantAppearanceReader appearance, ITenantAccessor tenant)
{
    /// <summary>The owner's for no subject. Null when neither chose one.</summary>
    public async Task<TimeFormatPreference?> ResolveAsync(Guid? subjectId, CancellationToken ct = default)
    {
        var preferences = subjectId is { } id ? (await subjects.GetAsync(id, ct))?.Preferences : null;
        return EnumWireNames<TimeFormatPreference>.Parse(
            UserDisplayPreferences.Deserialize(preferences).TimeFormat
            ?? (await appearance.GetTenantAppearanceAsync(tenant.TenantId, ct)).TimeFormat);
    }
}
