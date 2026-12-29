using System.Security.Cryptography;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Generates and verifies single-use recovery codes for break-glass account access.
/// Each code consists of two 5-character segments from a reduced unambiguous alphabet,
/// separated by a hyphen. Codes are stored as per-code salted PBKDF2-HMAC-SHA256 hashes, which
/// depend on no instance secret; only the hashes reach <see cref="IRecoveryCodeRepository"/>.
/// </summary>
/// <seealso cref="IRecoveryCodeService"/>
public class RecoveryCodeService : IRecoveryCodeService
{
    private const int CodeCount = 8;
    private const int SegmentLength = 5;
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private const int SaltSize = 16;
    private const int HashSize = 32;
    private const int Iterations = 100_000;
    private const string HashAlgorithm = "pbkdf2-sha256";

    // A code is checked against at least CodeCount slots, one derivation each, so an attempt costs
    // the same whether the subject exists and holds codes or not; the padding salt is what the
    // empty slots derive against. Every row is parsed at the one iteration count for the same reason.
    private static readonly byte[] DummySalt = RandomNumberGenerator.GetBytes(SaltSize);

    private readonly IRecoveryCodeRepository _codes;
    private readonly IPasskeyCredentialRepository _passkeys;
    private readonly Func<string, byte[], byte[]> _derive;

    public RecoveryCodeService(IRecoveryCodeRepository codes, IPasskeyCredentialRepository passkeys)
        : this(codes, passkeys, Derive)
    {
    }

    internal RecoveryCodeService(
        IRecoveryCodeRepository codes, IPasskeyCredentialRepository passkeys, Func<string, byte[], byte[]> derive)
    {
        _codes = codes ?? throw new ArgumentNullException(nameof(codes));
        _passkeys = passkeys ?? throw new ArgumentNullException(nameof(passkeys));
        _derive = derive;
    }

    /// <inheritdoc />
    public async Task<List<string>> GenerateCodesAsync(Guid subjectId)
    {
        var (codes, hashes) = NewCodes();
        await _codes.ReplaceAsync(subjectId, hashes, DateTime.UtcNow, CancellationToken.None);
        return codes;
    }

    private (List<string> Codes, List<string> Hashes) NewCodes()
    {
        var codes = new List<string>(CodeCount);
        var hashes = new List<string>(CodeCount);

        for (var i = 0; i < CodeCount; i++)
        {
            var code = GenerateCode();
            codes.Add(code);
            hashes.Add(Hash(NormalizeCode(code)));
        }

        return (codes, hashes);
    }

    /// <inheritdoc />
    public async Task<List<string>?> GenerateFirstCodesAsync(Guid subjectId)
    {
        if (await _codes.AnyAsync(subjectId, CancellationToken.None))
            return null;

        var (codes, hashes) = NewCodes();
        return await _codes.StoreFirstAsync(subjectId, hashes, DateTime.UtcNow, CancellationToken.None) ? codes : null;
    }

    /// <inheritdoc />
    public async Task<List<string>?> GenerateFirstCodesForSignInAsync(Guid subjectId, bool showsRecoveryCodes) =>
        showsRecoveryCodes && await _passkeys.CountAsync(subjectId, CancellationToken.None) > 0
            ? await GenerateFirstCodesAsync(subjectId)
            : null;

    /// <inheritdoc />
    public async Task<bool> VerifyAndConsumeAsync(Guid? subjectId, string code, Func<Guid, Task<bool>>? spend = null)
    {
        var live = await _codes.GetLiveAsync(subjectId ?? Guid.Empty, CancellationToken.None);

        var normalized = NormalizeCode(code);

        Guid? matchedId = null;

        for (var i = 0; i < Math.Max(CodeCount, live.Count); i++)
        {
            var candidate = i < live.Count ? TryParseHash(live[i].CodeHash) : null;
            var derived = _derive(normalized, candidate?.Salt ?? DummySalt);

            if (candidate is not null && CryptographicOperations.FixedTimeEquals(derived, candidate.Hash))
            {
                matchedId = live[i].Id;
            }
        }

        if (matchedId is not { } verified)
        {
            return false;
        }

        return spend is null
            ? await _codes.TryConsumeAsync(verified, DateTime.UtcNow, CancellationToken.None)
            : await spend(verified);
    }

    /// <inheritdoc />
    public Task InvalidateAllAsync(Guid subjectId, DbUnitOfWork? unit = null) =>
        (unit is null ? _codes : new RecoveryCodeRepository(unit)).InvalidateLiveAsync(subjectId, DateTime.UtcNow, CancellationToken.None);

    /// <inheritdoc />
    public Task<int> GetRemainingCountAsync(Guid subjectId) =>
        _codes.CountLiveAsync(subjectId, CancellationToken.None);

    /// <inheritdoc />
    public Task<bool> HasCodesAsync(Guid subjectId) =>
        _codes.HasCodesAsync(subjectId, CancellationToken.None);

    /// <inheritdoc />
    public async Task<bool> WereCodesResetAsync(Guid subjectId)
    {
        if (!await _codes.AnyInvalidatedAsync(subjectId, CancellationToken.None))
        {
            return false;
        }

        return await _codes.CountLiveAsync(subjectId, CancellationToken.None) == 0;
    }

    /// <summary>
    /// Generates a single recovery code in <c>XXXXX-XXXXX</c> format using <see cref="Alphabet"/>.
    /// </summary>
    private static string GenerateCode()
    {
        var segment1 = GenerateSegment();
        var segment2 = GenerateSegment();
        return $"{segment1}-{segment2}";
    }

    /// <summary>
    /// Generates a single segment of <see cref="SegmentLength"/> characters from <see cref="Alphabet"/>
    /// using a cryptographically secure RNG.
    /// </summary>
    private static string GenerateSegment()
    {
        var chars = new char[SegmentLength];
        for (var i = 0; i < SegmentLength; i++)
        {
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }
        return new string(chars);
    }

    /// <summary>
    /// Normalises a code by converting to uppercase and stripping hyphens,
    /// ensuring consistent hashing regardless of user input formatting.
    /// </summary>
    private static string NormalizeCode(string code)
    {
        return code.ToUpperInvariant().Replace("-", "");
    }

    /// <summary>
    /// Hashes a normalised code with a fresh random salt, returning the self-describing
    /// <c>pbkdf2-sha256$iterations$salt$hash</c> string stored in the database.
    /// </summary>
    private string Hash(string normalizedCode)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = _derive(normalizedCode, salt);

        return $"{HashAlgorithm}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    private static ParsedHash? TryParseHash(string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != HashAlgorithm)
        {
            return null;
        }

        if (!int.TryParse(parts[1], out var iterations) || iterations != Iterations)
        {
            return null;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var hash = Convert.FromBase64String(parts[3]);
            if (salt.Length != SaltSize || hash.Length != HashSize)
            {
                return null;
            }

            return new ParsedHash(salt, hash);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal static byte[] Derive(string normalizedCode, byte[] salt) =>
        KeyDerivation.Pbkdf2(
            password: normalizedCode,
            salt: salt,
            prf: KeyDerivationPrf.HMACSHA256,
            iterationCount: Iterations,
            numBytesRequested: HashSize);

    private sealed record ParsedHash(byte[] Salt, byte[] Hash);
}
