using System.Security.Cryptography;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Manages OAuth Device Authorization Grant (RFC 8628) device codes, including creation,
/// user-code lookup, and approval/denial flows.
/// </summary>
/// <seealso cref="IOAuthDeviceCodeService"/>
/// <seealso cref="IOAuthGrantService"/>
public class OAuthDeviceCodeService : IOAuthDeviceCodeService
{
    /// <summary>
    /// Reduced alphabet for user codes: no vowels (avoid forming words),
    /// no ambiguous characters (0/O/I/L/1).
    /// </summary>
    private const string UserCodeAlphabet = "BCDFGHJKMNPQRSTVWXYZ23456789";

    private const int UserCodeLength = 8;
    private const int MaxUserCodeRetries = 5;
    private const int DeviceCodeExpirationMinutes = 30;
    private const int DefaultPollingInterval = 5;

    private readonly IOAuthTokenRepository _tokens;
    private readonly IJwtService _jwtService;
    private readonly IOAuthClientService _clientService;
    private readonly INocturneDbContextFactory _contexts;
    private readonly GrantConsentService _consent;
    private readonly TimeProvider _time;
    private readonly ILogger<OAuthDeviceCodeService> _logger;

    /// <summary>
    /// Initialises a new <see cref="OAuthDeviceCodeService"/>.
    /// </summary>
    /// <param name="tokens">The stored device codes.</param>
    /// <param name="jwtService">Used to generate and hash the opaque device code value.</param>
    /// <param name="clientService">Used to look up registered OAuth clients by ID.</param>
    /// <param name="contexts">Opens the unit of work an approval writes its grant and its decision on.</param>
    /// <param name="consent">Writes the grant an approval creates or widens.</param>
    /// <param name="time">Clock for device-code expiration and decisions.</param>
    /// <param name="logger">Logger instance.</param>
    public OAuthDeviceCodeService(
        IOAuthTokenRepository tokens,
        IJwtService jwtService,
        IOAuthClientService clientService,
        INocturneDbContextFactory contexts,
        GrantConsentService consent,
        TimeProvider time,
        ILogger<OAuthDeviceCodeService> logger
    )
    {
        _tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
        _jwtService = jwtService;
        _clientService = clientService;
        _contexts = contexts;
        _consent = consent;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<DeviceCodeResult> CreateDeviceCodeAsync(
        string clientId,
        IEnumerable<string> scopes,
        CancellationToken ct = default
    )
    {
        // Generate a crypto-random device code and hash it for storage
        var deviceCode = _jwtService.GenerateRefreshToken();
        var deviceCodeHash = _jwtService.HashRefreshToken(deviceCode);

        // Generate a unique user code with collision retry
        string userCode = null!;
        for (var attempt = 0; attempt < MaxUserCodeRetries; attempt++)
        {
            userCode = GenerateUserCode();
            var normalized = NormalizeUserCode(userCode);

            var exists = await _tokens.UserCodeExistsAsync(normalized, ct);

            if (!exists)
                break;

            if (attempt == MaxUserCodeRetries - 1)
            {
                _logger.LogError(
                    "Failed to generate a unique user code after {MaxRetries} attempts for client {ClientId}",
                    MaxUserCodeRetries,
                    LogText.Sanitize(clientId)
                );
                throw new InvalidOperationException(
                    $"Failed to generate a unique user code after {MaxUserCodeRetries} attempts"
                );
            }

            _logger.LogWarning(
                "User code collision on attempt {Attempt} for client {ClientId}, retrying",
                attempt + 1,
                LogText.Sanitize(clientId)
            );
        }

        var scopesList = scopes.ToList();
        var normalizedUserCode = NormalizeUserCode(userCode);

        var id = await _tokens.StoreDeviceCodeAsync(
            new NewDeviceCode(
                clientId,
                deviceCodeHash,
                normalizedUserCode,
                scopesList,
                _time.GetUtcNow().UtcDateTime.AddMinutes(DeviceCodeExpirationMinutes),
                DefaultPollingInterval),
            ct);

        _logger.LogInformation(
            "Created device code {DeviceCodeId} for client {ClientId}",
            id,
            LogText.Sanitize(clientId)
        );

        return new DeviceCodeResult
        {
            DeviceCode = deviceCode,
            UserCode = userCode,
            ExpiresIn = DeviceCodeExpirationMinutes * 60,
            Interval = DefaultPollingInterval,
        };
    }

    /// <inheritdoc />
    public async Task<DeviceCodeInfo?> GetByUserCodeAsync(
        string userCode,
        CancellationToken ct = default
    )
    {
        var normalized = NormalizeUserCode(userCode);

        var entity = await _tokens.FindDeviceCodeByUserCodeAsync(normalized, ct);

        if (entity == null)
        {
            _logger.LogWarning("No device code has the user code that was entered");
            return null;
        }

        var isExpired = IsExpired(entity);
        _logger.LogInformation(
            "Found device code: id={Id}, expired={Expired}, approved={Approved}, denied={Denied}",
            entity.Id,
            isExpired,
            entity.IsApproved,
            entity.IsDenied
        );

        // Look up client display name
        var client = await _clientService.GetClientAsync(entity.ClientId, ct);

        return new DeviceCodeInfo
        {
            Id = entity.Id,
            UserCode = entity.UserCode,
            ClientId = entity.ClientId,
            ClientDisplayName = client?.DisplayName,
            Scopes = entity.Scopes.ToList(),
            IsExpired = isExpired,
            IsApproved = entity.IsApproved,
            IsDenied = entity.IsDenied,
        };
    }

    /// <inheritdoc />
    public async Task<bool> ApproveDeviceCodeAsync(
        string userCode,
        Guid subjectId,
        IReadOnlySet<string> approverScopes,
        bool limitTo24Hours = false,
        CancellationToken ct = default
    )
    {
        var normalized = NormalizeUserCode(userCode);

        var entity = await _tokens.FindDeviceCodeByUserCodeAsync(normalized, ct);

        if (entity == null)
        {
            _logger.LogWarning("Attempted to approve a device code that does not exist");
            return false;
        }

        if (IsExpired(entity))
        {
            _logger.LogWarning("Attempted to approve expired device code {DeviceCodeId}", entity.Id);
            return false;
        }

        if (entity.IsApproved)
        {
            _logger.LogWarning(
                "Attempted to approve already-approved device code {DeviceCodeId}",
                entity.Id
            );
            return false;
        }

        if (entity.IsDenied)
        {
            _logger.LogWarning(
                "Attempted to approve already-denied device code {DeviceCodeId}",
                entity.Id
            );
            return false;
        }

        // Find the client entity so we can create a grant against the internal ID
        var client = await _clientService.GetClientAsync(entity.ClientId, ct);
        if (client == null)
        {
            _logger.LogWarning(
                "Cannot approve device code {DeviceCodeId}: client {ClientId} no longer registered",
                entity.Id, entity.ClientId);
            return false;
        }

        var scopes = Scope.CapAt(entity.Scopes, approverScopes);
        if (scopes.Count == 0)
        {
            _logger.LogWarning(
                "Cannot approve device code {DeviceCodeId}: the approver holds none of the requested scopes",
                entity.Id);
            return false;
        }

        await using var unit = await DbUnitOfWork.OpenAsync(_contexts, ct);
        var codes = new OAuthTokenRepository(unit);
        StagedGrantConsent consent;
        try
        {
            consent = await unit.CommitJudgedByCommitAsync(
                async token =>
                {
                    var staged = await _consent.StageAsync(
                        unit,
                        client.Id,
                        subjectId,
                        scopes,
                        limitTo24Hours: limitTo24Hours,
                        approvedByDeviceCode: true,
                        ct: token);
                    if (staged is null)
                        throw new RefusedCommitException<ApprovalRefusal>(ApprovalRefusal.NotAMember);

                    if (!await codes.ApproveDeviceCodeAsync(entity.Id, subjectId, staged.Grant.Id, _time.GetUtcNow().UtcDateTime, token))
                        throw new RefusedCommitException<ApprovalRefusal>(ApprovalRefusal.NoLongerPending);
                    return staged;
                },
                standsWithoutCheck: _ => false,
                ct: ct);
        }
        catch (RefusedCommitException<ApprovalRefusal> refused)
        {
            _logger.LogWarning(
                "Cannot approve device code {DeviceCodeId}: {Refusal}",
                entity.Id,
                refused.Refusal == ApprovalRefusal.NotAMember
                    ? "the approver holds no membership of the tenant"
                    : "it is no longer pending");
            return false;
        }

        _consent.LogCommitted(consent);
        var grant = consent.Grant;

        _logger.LogInformation(
            "Device code {DeviceCodeId} approved by subject {SubjectId} for client {ClientId}, created grant {GrantId} of type {GrantType}",
            entity.Id,
            subjectId,
            entity.ClientId,
            grant.Id,
            grant.GrantType
        );

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> DenyDeviceCodeAsync(string userCode, CancellationToken ct = default)
    {
        var normalized = NormalizeUserCode(userCode);

        var entity = await _tokens.FindDeviceCodeByUserCodeAsync(normalized, ct);

        if (entity == null)
        {
            _logger.LogWarning("Attempted to deny a device code that does not exist");
            return false;
        }

        if (IsExpired(entity))
        {
            _logger.LogWarning("Attempted to deny expired device code {DeviceCodeId}", entity.Id);
            return false;
        }

        if (entity.IsApproved)
        {
            _logger.LogWarning(
                "Attempted to deny already-approved device code {DeviceCodeId}",
                entity.Id
            );
            return false;
        }

        if (entity.IsDenied)
        {
            _logger.LogWarning(
                "Attempted to deny already-denied device code {DeviceCodeId}",
                entity.Id
            );
            return false;
        }

        if (!await _tokens.DenyDeviceCodeAsync(entity.Id, _time.GetUtcNow().UtcDateTime, ct))
        {
            _logger.LogWarning(
                "Cannot deny device code {DeviceCodeId}: it is no longer pending",
                entity.Id);
            return false;
        }

        _logger.LogInformation(
            "Device code {DeviceCodeId} denied for client {ClientId}",
            entity.Id,
            entity.ClientId
        );

        return true;
    }

    private enum ApprovalRefusal
    {
        NoLongerPending,
        NotAMember,
    }

    private bool IsExpired(DeviceCodeRecord code) => code.ExpiresAt <= _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Normalises a user code by stripping hyphens and spaces and converting to uppercase.
    /// Ensures that <c>abcd-1234</c>, <c>ABCD 1234</c>, and <c>abcd1234</c> all match
    /// the stored database format.
    /// </summary>
    /// <param name="userCode">The raw user-entered or generated code.</param>
    /// <returns>The normalised code suitable for database lookup.</returns>
    private static string NormalizeUserCode(string userCode)
    {
        return userCode
            .Replace("-", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal)
            .ToUpperInvariant();
    }

    /// <summary>
    /// Generates a cryptographically random user code using the reduced <see cref="UserCodeAlphabet"/>.
    /// </summary>
    /// <remarks>Format is <c>XXXX-YYYY</c> — eight characters from the reduced alphabet separated by a hyphen.</remarks>
    /// <returns>A formatted user code string.</returns>
    private static string GenerateUserCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(UserCodeLength);
        var chars = new char[UserCodeLength];

        for (var i = 0; i < UserCodeLength; i++)
        {
            chars[i] = UserCodeAlphabet[bytes[i] % UserCodeAlphabet.Length];
        }

        // Format as XXXX-YYYY
        return $"{new string(chars, 0, 4)}-{new string(chars, 4, 4)}";
    }
}
