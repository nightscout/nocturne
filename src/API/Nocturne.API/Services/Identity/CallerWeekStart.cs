using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// The caller's regional first day of the week (<see cref="FirstDayOfWeek"/>), so a report's weeks start where the
/// caller's calendar starts them. Monday for a caller who is no subject, such as a share link.
/// </summary>
public sealed class CallerWeekStart(ISubjectRepository subjects, IAuditContext caller)
{
    public async Task<DayOfWeek> ResolveAsync(CancellationToken ct)
    {
        if (caller.SubjectId is not { } subjectId || await subjects.GetAsync(subjectId, ct) is not { } subject)
            return DayOfWeek.Monday;

        return FirstDayOfWeek.Resolve(
            UserDisplayPreferences.Deserialize(subject.Preferences).RegionFormat,
            string.IsNullOrEmpty(subject.PreferredLanguage) ? UserDisplayPreferences.DefaultLanguage : subject.PreferredLanguage);
    }
}
