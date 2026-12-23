using Nocturne.Core.Contracts.Auth;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Service for managing single-use recovery codes for break-glass account access.
/// </summary>
/// <seealso cref="IPasskeyService"/>
/// <seealso cref="ITotpService"/>
public interface IRecoveryCodeService
{
    /// <summary>Generates a fresh set of recovery codes, replacing any existing ones.</summary>
    Task<List<string>> GenerateCodesAsync(Guid subjectId);

    /// <summary>
    /// Generates the subject's first set of codes, or returns <see langword="null"/> when the
    /// subject holds a code of any state: live, used or invalidated.
    /// </summary>
    /// <remarks>
    /// A subject with no codes has never been shown any. Every flow that answers with codes beside a
    /// session generates them only once the session is issued, so a failure before that leaves no
    /// codes and the subject's next passkey sign-in issues them. Codes used up or invalidated keep
    /// their rows, and only <see cref="GenerateCodesAsync"/> renews them.
    /// </remarks>
    Task<List<string>?> GenerateFirstCodesAsync(Guid subjectId);

    /// <summary>
    /// The first codes a completed sign-in gives: <see cref="GenerateFirstCodesAsync"/>, when the
    /// caller shows them and the subject holds a passkey, else <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// The passkey is checked because a sign-in finished at the authenticator step may have begun
    /// with a provider login, and a member with no passkey is one the codes do not serve: a code
    /// signs in only by recovering a passkey. The rule belongs here so that every sign-in answering
    /// with codes applies the same one.
    /// </remarks>
    Task<List<string>?> GenerateFirstCodesForSignInAsync(Guid subjectId, bool showsRecoveryCodes);

    /// <summary>
    /// Verifies a recovery code and consumes it so it cannot be reused. A null subject id is
    /// padded to the same hashing cost as a known one and always fails.
    /// </summary>
    /// <param name="subjectId">Whose code it is; null when no such account is known.</param>
    /// <param name="code">The code as it was typed.</param>
    /// <param name="spend">
    /// Spends the code that verified, given its id, and says whether it did; it runs for no other code. A
    /// caller that stores what the code buys spends it here with
    /// <see cref="IRecoveryCodeRepository.TryConsumeAsync"/> in that store's own commit. Null spends it alone.
    /// </param>
    Task<bool> VerifyAndConsumeAsync(Guid? subjectId, string code, Func<Guid, Task<bool>>? spend = null);

    /// <summary>
    /// Invalidates every unused code the subject holds, so <see cref="WereCodesResetAsync"/>
    /// prompts them for a fresh set. With <paramref name="unit"/>, commits with its owner's writes or
    /// not at all.
    /// </summary>
    Task InvalidateAllAsync(Guid subjectId, DbUnitOfWork? unit = null);

    /// <summary>Returns the number of unused recovery codes remaining for the subject.</summary>
    Task<int> GetRemainingCountAsync(Guid subjectId);

    /// <summary>Returns whether the subject has any recovery codes that have not been invalidated.</summary>
    Task<bool> HasCodesAsync(Guid subjectId);

    /// <summary>
    /// Returns whether the subject has invalidated codes and none live.
    /// </summary>
    Task<bool> WereCodesResetAsync(Guid subjectId);
}
