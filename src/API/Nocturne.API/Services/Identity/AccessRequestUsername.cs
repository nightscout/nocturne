using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// The username an approval of an access request writes to the membership it makes and to the
/// pending subject, so the unique index over a tenant's member usernames decides a race for it.
/// </summary>
internal static class AccessRequestUsername
{
    private const int MaxAttempts = 3;

    /// <summary>
    /// The username the request asked for while no member of <paramref name="tenantId"/> holds it,
    /// kept as it is even when it breaks <see cref="UsernameRules"/>; otherwise the first free one
    /// <see cref="UsernameRules.FirstFreeAsync"/> makes from it.
    /// </summary>
    public static async Task<string> ChooseAsync(
        ITenantMembershipRepository members, Guid tenantId, SubjectRecord subject, CancellationToken ct)
    {
        Task<bool> IsHeld(string candidate) => members.MemberHoldsUsernameAsync(tenantId, candidate, ct, subject.Id);

        return subject.Username is { } requested && !await IsHeld(requested)
            ? requested
            : await UsernameRules.FirstFreeAsync(subject.Username ?? subject.Name, IsHeld);
    }

    /// <summary>
    /// Runs <paramref name="approve"/> again, in a new unit that chooses again, while a member takes the
    /// username it chose between the choice and the save.
    /// </summary>
    /// <exception cref="DbUpdateException">Members took the username at every attempt.</exception>
    public static async Task<T> RetryAsync<T>(Func<Task<T>> approve)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await approve();
            }
            catch (DbUpdateException ex) when (ex.IsMemberUsernameViolation() && attempt < MaxAttempts)
            {
                continue;
            }
        }
    }
}
