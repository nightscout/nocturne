using Nocturne.Core.Models.Identity;

namespace Nocturne.Core.Contracts.Identity;

/// <summary>Instance-wide policies a platform admin sets.</summary>
public interface IPlatformPolicyRepository
{
    /// <summary>The current policy, or the defaults when none was saved.</summary>
    Task<PlatformPolicy> GetAsync(CancellationToken ct);

    /// <summary>
    /// Sets the switches <paramref name="update"/> names in one statement, so two updates of different
    /// switches at the same moment both land, and returns the policy after it.
    /// </summary>
    Task<PlatformPolicy> UpdateAsync(PlatformPolicyUpdate update, CancellationToken ct);

    /// <summary>
    /// <see cref="UpdateAsync"/>, also returning the policy as it was. Both are read under the lock
    /// the update holds, so of two changes at the same moment each reports what it replaced.
    /// </summary>
    Task<PlatformPolicyChange> ChangeAsync(PlatformPolicyUpdate update, CancellationToken ct);
}
