using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Helpers;
using Nocturne.API.Models.DevOnly;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.DevOnly;
using Nocturne.API.Services.Seeding;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Controllers.V4.DevOnly;

/// <summary>
/// Dev-only admin controller for snapshot export/import and connector sync.
/// Conditionally excluded from production builds.
/// </summary>
/// <seealso cref="IConnectorSyncService"/>
/// <seealso cref="ITenantService"/>
[ApiController]
[Route("api/v4/dev-only/admin")]
[AllowAnonymous]
[AllowDuringSetup]
[Produces("application/json")]
public class DevAdminController : ControllerBase
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly ITenantMembershipRepository _members;
    private readonly ISubjectRepository _subjects;
    private readonly IPasskeyCredentialRepository _passkeys;
    private readonly ISecretEncryptionService _encryption;
    private readonly ITenantService _tenantService;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;
    private readonly IEnumerable<IConnectorCacheInvalidator> _connectorInvalidators;
    private readonly ILogger<DevAdminController> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// Initializes a new instance of <see cref="DevAdminController"/>.
    /// </summary>
    /// <param name="contexts">Opens the context each action reads and writes on.</param>
    /// <param name="members">Lists a tenant's members, to pick the one that sample data or recovery mode targets.</param>
    /// <param name="subjects">Where the dev identity fixture's subjects are seeded.</param>
    /// <param name="passkeys">Where the dev identity fixture's passkeys are seeded.</param>
    /// <param name="encryption">Service for secret encryption/decryption in snapshots.</param>
    /// <param name="tenantService">Service for tenant lifecycle management.</param>
    /// <param name="cache">Tenant-resolution cache, which a restored snapshot invalidates.</param>
    /// <param name="timeProvider">Clock that stamps seeded fixture credentials.</param>
    /// <param name="connectorInvalidators">Told of each connector configuration an import writes, as the configuration service tells them of its writes.</param>
    /// <param name="logger">Logger instance.</param>
    public DevAdminController(
        INocturneDbContextFactory contexts,
        ITenantMembershipRepository members,
        ISubjectRepository subjects,
        IPasskeyCredentialRepository passkeys,
        ISecretEncryptionService encryption,
        ITenantService tenantService,
        IMemoryCache cache,
        TimeProvider timeProvider,
        IEnumerable<IConnectorCacheInvalidator> connectorInvalidators,
        ILogger<DevAdminController> logger
    )
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _members = members;
        _subjects = subjects;
        _passkeys = passkeys;
        _encryption = encryption;
        _tenantService = tenantService;
        _cache = cache;
        _time = timeProvider;
        _connectorInvalidators = connectorInvalidators;
        _logger = logger;
    }

    /// <summary>
    /// What the configuration service does after each of its writes: the token caches drop the
    /// connector's session and its poller makes the tenant's job ledger row due a minute after the write.
    /// </summary>
    private void InvalidateConnector(string connectorName, Guid tenantId)
    {
        foreach (var invalidator in _connectorInvalidators)
            invalidator.Invalidate(connectorName, tenantId);
    }

    // ── Export ───────────────────────────────────────────────────────────

    /// <summary>
    /// Export a full snapshot of all tenants and their identity/config data.
    /// Secrets are decrypted to plaintext for portability.
    /// </summary>
    [HttpGet("snapshot")]
    public async Task<ActionResult<DevSnapshotDto>> ExportSnapshot(CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        _logger.LogInformation("Dev snapshot export started");

        var tenants = await db.Tenants.AsNoTracking().ToListAsync(ct);
        var tenantSnapshots = new List<TenantSnapshotDto>();

        foreach (var tenant in tenants)
        {
            // Set RLS GUC for tenant-scoped queries
            await db.PinTenantAsync(tenant.Id, ct);

            // Query tenant-scoped entities
            var roles = await db.TenantRoles
                .AsNoTracking()
                .Where(r => r.TenantId == tenant.Id)
                .ToListAsync(ct);

            // A remote account is left out: the snapshot carries no home server, so an import would
            // bring it back as an account of this server.
            var members = await db.TenantMembers
                .AsNoTracking()
                .Where(m => m.TenantId == tenant.Id && AccountOfThisServer.Is(m.Subject!.Kind))
                .ToListAsync(ct);

            var memberIds = members.Select(m => m.Id).ToList();
            var memberRoles = await db.TenantMemberRoles
                .AsNoTracking()
                .Where(mr => memberIds.Contains(mr.TenantMemberId))
                .ToListAsync(ct);

            var oauthClients = await db.OAuthClients
                .AsNoTracking()
                .Where(c => c.TenantId == tenant.Id)
                .ToListAsync(ct);

            var connectorConfigs = await db.ConnectorConfigurations
                .AsNoTracking()
                .Where(c => c.TenantId == tenant.Id)
                .ToListAsync(ct);

            // Collect subject IDs from members and query non-scoped entities
            var subjectIds = members.Select(m => m.SubjectId).Distinct().ToList();

            var subjects = await db.Subjects
                .AsNoTracking()
                .Where(s => subjectIds.Contains(s.Id))
                .ToListAsync(ct);

            var passkeys = await db.PasskeyCredentials
                .AsNoTracking()
                .Where(p => subjectIds.Contains(p.SubjectId))
                .ToListAsync(ct);

            tenantSnapshots.Add(new TenantSnapshotDto
            {
                Tenant = new TenantEntityDto
                {
                    Id = tenant.Id,
                    Slug = tenant.Slug,
                    DisplayName = tenant.DisplayName,
                    IsActive = tenant.IsActive,
                    LastReadingAt = tenant.LastReadingAt,
                    AllowAccessRequests = tenant.AllowAccessRequests,
                    SysCreatedAt = tenant.SysCreatedAt,
                    SysUpdatedAt = tenant.SysUpdatedAt,
                },
                Subjects = subjects.Select(s => new SubjectEntityDto
                {
                    Id = s.Id,
                    Name = s.Name,
                    Username = s.Username,
                    Email = s.Email,
                    Notes = s.Notes,
                    IsActive = s.IsActive,
                    IsSystemSubject = s.IsSystemSubject,
                    CreatedAt = s.CreatedAt,
                    UpdatedAt = s.UpdatedAt,
                    LastLoginAt = s.LastLoginAt,
                    OriginalId = s.OriginalId,
                    PreferredLanguage = s.PreferredLanguage,
                    ApprovalStatus = s.ApprovalStatus,
                    AccessRequestMessage = s.AccessRequestMessage,
                    IsPlatformAdmin = s.IsPlatformAdmin,
                }).ToList(),
                PasskeyCredentials = passkeys.Select(p => new PasskeyCredentialEntityDto
                {
                    Id = p.Id,
                    SubjectId = p.SubjectId,
                    CredentialId = Convert.ToBase64String(p.CredentialId),
                    PublicKey = Convert.ToBase64String(p.PublicKey),
                    SignCount = p.SignCount,
                    Transports = p.Transports,
                    Label = p.Label,
                    CreatedAt = p.CreatedAt,
                    LastUsedAt = p.LastUsedAt,
                    AaGuid = p.AaGuid,
                }).ToList(),
                Roles = roles.Select(r => new TenantRoleEntityDto
                {
                    Id = r.Id,
                    TenantId = r.TenantId,
                    Name = r.Name,
                    Slug = r.Slug,
                    Description = r.Description,
                    Permissions = r.Permissions,
                    IsSystem = r.IsSystem,
                    SysCreatedAt = r.SysCreatedAt,
                    SysUpdatedAt = r.SysUpdatedAt,
                }).ToList(),
                Members = members.Select(m => new TenantMemberEntityDto
                {
                    Id = m.Id,
                    TenantId = m.TenantId,
                    SubjectId = m.SubjectId,
                    SysCreatedAt = m.SysCreatedAt,
                    SysUpdatedAt = m.SysUpdatedAt,
                    DirectPermissions = m.DirectPermissions,
                    Label = m.Label,
                    LimitTo24Hours = m.LimitTo24Hours,
                    CreatedFromInviteId = m.CreatedFromInviteId,
                    LastUsedAt = m.LastUsedAt,
                    LastUsedIp = m.LastUsedIp,
                    LastUsedUserAgent = m.LastUsedUserAgent,
                    PausedAt = m.PausedAt,
                }).ToList(),
                MemberRoles = memberRoles.Select(mr => new TenantMemberRoleEntityDto
                {
                    Id = mr.Id,
                    TenantMemberId = mr.TenantMemberId,
                    TenantRoleId = mr.TenantRoleId,
                    SysCreatedAt = mr.SysCreatedAt,
                }).ToList(),
                OAuthClients = oauthClients.Select(c => new OAuthClientEntityDto
                {
                    Id = c.Id,
                    TenantId = c.TenantId,
                    ClientId = c.ClientId,
                    SoftwareId = c.SoftwareId,
                    ClientName = c.ClientName,
                    ClientUri = c.ClientUri,
                    LogoUri = c.LogoUri,
                    CreatedFromIp = c.CreatedFromIp,
                    DisplayName = c.DisplayName,
                    IsKnown = c.IsKnown,
                    RedirectUris = c.RedirectUris,
                    CreatedAt = c.CreatedAt,
                    UpdatedAt = c.UpdatedAt,
                }).ToList(),
                ConnectorConfigurations = connectorConfigs.Select(c =>
                {
                    Dictionary<string, string>? plaintext = null;
                    try
                    {
                        var encrypted = SecretMap.Parse(c.SecretsJson);
                        if (encrypted.Count > 0 && _encryption.IsConfigured)
                            plaintext = _encryption.DecryptSecrets(encrypted);
                        else if (encrypted.Count > 0)
                            _logger.LogWarning(
                                "Encryption not configured; skipping secret decryption for connector {Id}",
                                c.Id);
                    }
                    catch (JsonException ex)
                    {
                        _logger.LogWarning(ex,
                            "Stored secrets for connector config {Id} are not valid JSON", c.Id);
                    }

                    return new ConnectorConfigSnapshotDto
                    {
                        Id = c.Id,
                        TenantId = c.TenantId,
                        ConnectorName = c.ConnectorName,
                        ConfigurationJson = ConnectorAddressStore
                            .Reveal(_encryption, ConnectorAddresses.Of(c.ConnectorName), c.ConfigurationJson, c.EncryptedAddressesJson, out _).RootElement.GetRawText(),
                        SecretsPlaintext = plaintext,
                        SchemaVersion = c.SchemaVersion,
                        LastModified = c.LastModified,
                        ModifiedBy = c.ModifiedBy,
                        SysCreatedAt = c.SysCreatedAt,
                        SysUpdatedAt = c.SysUpdatedAt,
                        LastSyncAttempt = c.LastSyncAttempt,
                        LastSuccessfulSync = c.LastSuccessfulSync,
                        LastErrorMessage = c.LastErrorMessage,
                        LastErrorReason = c.LastErrorReason,
                        LastErrorRead = c.LastErrorRead,
                        LastErrorReadStatus = c.LastErrorReadStatus,
                        LastErrorAt = c.LastErrorAt,
                        IsHealthy = c.IsHealthy,
                    };
                }).ToList(),
            });
        }

        var snapshot = new DevSnapshotDto
        {
            ExportedAt = DateTime.UtcNow,
            Tenants = tenantSnapshots,
        };

        _logger.LogInformation("Dev snapshot export completed: {TenantCount} tenants", tenants.Count);
        return Ok(snapshot);
    }

    // ── Import ───────────────────────────────────────────────────────────

    /// <summary>
    /// Import a snapshot, replacing all identity/config data.
    /// Wraps the entire operation in a transaction.
    /// </summary>
    /// <remarks>
    /// Creation and update timestamps do not round-trip: every restored row is stamped with the
    /// restore time, because <see cref="Infrastructure.Data.Entities.ISystemTimestamped"/>,
    /// <see cref="Infrastructure.Data.Entities.IEntityTimestamped"/> and
    /// <see cref="Infrastructure.Data.Entities.ConnectorConfigurationEntity.LastModified"/> are
    /// server-assigned on insert. A tenant or subject updated in place is stamped only if its columns changed.
    /// </remarks>
    [HttpPost("snapshot")]
    [ErrorEnvelope]
    public async Task<ActionResult> ImportSnapshot(
        [FromBody] DevSnapshotDto snapshot,
        CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        _logger.LogInformation("Dev snapshot import started ({TenantCount} tenants)",
            snapshot.Tenants.Count);

        var cachedTenants = await db.ExecuteInTransactionAsync(async token =>
        {
            // Declared inside the retryable body so a second attempt starts from an empty set.
            var resolvableTenants = new HashSet<(string Slug, string? ShareTokenHash)>();

            // Collect all subject IDs and passkey IDs from the snapshot for non-scoped upsert
            var allSubjectDtos = snapshot.Tenants.SelectMany(t => t.Subjects).ToList();
            var allPasskeyDtos = snapshot.Tenants.SelectMany(t => t.PasskeyCredentials).ToList();
            var allSubjectIds = allSubjectDtos.Select(s => s.Id).Distinct().ToList();
            var allPasskeyIds = allPasskeyDtos.Select(p => p.Id).Distinct().ToList();

            await DevSnapshotMemberships.LockMembersAsync(
                db,
                snapshot.Tenants.Select(t => t.Tenant.Id),
                snapshot.Tenants.SelectMany(t => t.Members).Select(m => (m.TenantId, m.SubjectId)),
                token);

            // Phase 1: Per-tenant scoped cleanup (must happen before subject deletion to avoid FK violations)
            foreach (var ts in snapshot.Tenants)
            {
                var tenantId = ts.Tenant.Id;
                await db.PinTenantAsync(tenantId, token);

                // Delete in FK-safe order: members -> roles -> OAuth clients -> connector configs
                await DevSnapshotMemberships.RemoveMembersOfTenantAsync(db, tenantId, token);

                var existingRoles = await db.TenantRoles
                    .Where(r => r.TenantId == tenantId)
                    .ToListAsync(token);
                db.TenantRoles.RemoveRange(existingRoles);

                var existingOAuthClients = await db.OAuthClients
                    .Where(c => c.TenantId == tenantId)
                    .ToListAsync(token);
                db.OAuthClients.RemoveRange(existingOAuthClients);

                var existingConnectorConfigs = await db.ConnectorConfigurations
                    .Where(c => c.TenantId == tenantId)
                    .ToListAsync(token);
                db.ConnectorConfigurations.RemoveRange(existingConnectorConfigs);

                await db.SaveChangesAsync(token);
            }

            // Phase 2: Non-scoped cleanup and upsert (passkeys first due to FK to subjects, then subjects)
            var existingPasskeys = await db.PasskeyCredentials
                .Where(p => allPasskeyIds.Contains(p.Id))
                .ToListAsync(token);
            db.PasskeyCredentials.RemoveRange(existingPasskeys);

            var existingSubjects = await db.Subjects
                .Where(s => allSubjectIds.Contains(s.Id))
                .ToListAsync(token);
            db.Subjects.RemoveRange(existingSubjects);
            await db.SaveChangesAsync(token);

            // Phase 3: Upsert tenants (update-or-insert to avoid cascade-deleting clinical data)
            foreach (var ts in snapshot.Tenants)
            {
                var td = ts.Tenant;
                var existingTenant = await db.Tenants.FindAsync([td.Id], token);

                if (existingTenant is not null)
                {
                    // A rename leaves the outgoing slug cached and still resolving to this row.
                    resolvableTenants.Add((existingTenant.Slug, existingTenant.ShareToken));

                    // Update scalar properties in-place
                    existingTenant.Slug = td.Slug;
                    existingTenant.DisplayName = td.DisplayName;
                    existingTenant.IsActive = td.IsActive;
                    existingTenant.LastReadingAt = td.LastReadingAt;
                    existingTenant.AllowAccessRequests = td.AllowAccessRequests;
                }
                else
                {
                    db.Tenants.Add(new()
                    {
                        Id = td.Id,
                        Slug = td.Slug,
                        DisplayName = td.DisplayName,
                        IsActive = td.IsActive,
                        LastReadingAt = td.LastReadingAt,
                        AllowAccessRequests = td.AllowAccessRequests,
                    });
                }

                resolvableTenants.Add((td.Slug, null));
            }
            await db.SaveChangesAsync(token);

            // Re-add subjects (deduplicated)
            var addedSubjectIds = new HashSet<Guid>();
            foreach (var s in allSubjectDtos)
            {
                if (!addedSubjectIds.Add(s.Id)) continue;
                var restored = new SubjectEntity()
                {
                    Id = s.Id,
                    Name = s.Name,
                    Username = s.Username,
                    Notes = s.Notes,
                    IsActive = s.IsActive,
                    IsSystemSubject = s.IsSystemSubject,
                    LastLoginAt = s.LastLoginAt,
                    OriginalId = s.OriginalId,
                    PreferredLanguage = s.PreferredLanguage,
                    ApprovalStatus = s.ApprovalStatus,
                    AccessRequestMessage = s.AccessRequestMessage,
                    IsPlatformAdmin = s.IsPlatformAdmin,
                };
                restored.SetEmail(s.Email);
                db.Subjects.Add(restored);
            }
            await db.SaveChangesAsync(token);

            // Re-add passkeys (deduplicated)
            var addedPasskeyIds = new HashSet<Guid>();
            foreach (var p in allPasskeyDtos)
            {
                if (!addedPasskeyIds.Add(p.Id)) continue;
                db.PasskeyCredentials.Add(new()
                {
                    Id = p.Id,
                    SubjectId = p.SubjectId,
                    CredentialId = Convert.FromBase64String(p.CredentialId),
                    PublicKey = Convert.FromBase64String(p.PublicKey),
                    SignCount = p.SignCount,
                    Transports = p.Transports,
                    Label = p.Label,
                    CreatedAt = p.CreatedAt,
                    LastUsedAt = p.LastUsedAt,
                    AaGuid = p.AaGuid,
                });
            }
            await db.SaveChangesAsync(token);

            // Phase 4: Per-tenant scoped inserts
            foreach (var ts in snapshot.Tenants)
            {
                var tenantId = ts.Tenant.Id;
                await db.PinTenantAsync(tenantId, token);

                // Insert roles
                foreach (var r in ts.Roles)
                {
                    db.TenantRoles.Add(new()
                    {
                        Id = r.Id,
                        TenantId = r.TenantId,
                        Name = r.Name,
                        Slug = r.Slug,
                        Description = r.Description,
                        Permissions = r.Permissions,
                        IsSystem = r.IsSystem,
                    });
                }

                // Insert members with their roles
                foreach (var m in ts.Members)
                {
                    await DevSnapshotMemberships.RestoreAsync(
                        db,
                        new()
                        {
                            Id = m.Id,
                            TenantId = m.TenantId,
                            SubjectId = m.SubjectId,
                            Label = m.Label,
                            LastUsedAt = m.LastUsedAt,
                            LastUsedIp = m.LastUsedIp,
                            LastUsedUserAgent = m.LastUsedUserAgent,
                            PausedAt = m.PausedAt,
                        },
                        new MembershipGrant(
                            ts.MemberRoles.Where(mr => mr.TenantMemberId == m.Id).Select(mr => mr.TenantRoleId).ToList(),
                            m.DirectPermissions, m.LimitTo24Hours, AccessEndsAt: null),
                        m.CreatedFromInviteId,
                        token);
                }

                // Insert OAuth clients
                foreach (var c in ts.OAuthClients)
                {
                    db.OAuthClients.Add(new()
                    {
                        Id = c.Id,
                        TenantId = c.TenantId,
                        ClientId = c.ClientId,
                        SoftwareId = c.SoftwareId,
                        ClientName = c.ClientName,
                        ClientUri = c.ClientUri,
                        LogoUri = c.LogoUri,
                        CreatedFromIp = c.CreatedFromIp,
                        DisplayName = c.DisplayName,
                        IsKnown = c.IsKnown,
                        RedirectUris = c.RedirectUris,
                    });
                }

                // Insert connector configurations (re-encrypt secrets)
                foreach (var c in ts.ConnectorConfigurations)
                {
                    var secretsJson = "{}";
                    if (c.SecretsPlaintext is { Count: > 0 })
                    {
                        if (_encryption.IsConfigured)
                        {
                            var encrypted = _encryption.EncryptSecrets(c.SecretsPlaintext);
                            secretsJson = JsonSerializer.Serialize(encrypted, JsonOptions);
                        }
                        else
                        {
                            _logger.LogWarning(
                                "Encryption not configured; skipping secret encryption for connector {Name}",
                                c.ConnectorName);
                        }
                    }

                    using var configuration = JsonDocument.Parse(c.ConfigurationJson);
                    var (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(
                        _encryption, ConnectorAddresses.Of(c.ConnectorName), configuration);
                    db.ConnectorConfigurations.Add(new()
                    {
                        Id = c.Id,
                        TenantId = c.TenantId,
                        ConnectorName = c.ConnectorName,
                        ConfigurationJson = configurationJson,
                        EncryptedAddressesJson = encryptedAddressesJson,
                        SecretsJson = secretsJson,
                        SchemaVersion = c.SchemaVersion,
                        ModifiedBy = c.ModifiedBy,
                        LastSyncAttempt = c.LastSyncAttempt,
                        LastSuccessfulSync = c.LastSuccessfulSync,
                        LastErrorMessage = c.LastErrorMessage,
                        LastErrorReason = c.LastErrorReason,
                        LastErrorRead = c.LastErrorRead,
                        LastErrorReadStatus = c.LastErrorReadStatus,
                        LastErrorAt = c.LastErrorAt,
                        IsHealthy = c.IsHealthy,
                    });
                }

                await db.SaveChangesAsync(token);
            }

            return resolvableTenants;
        }, ct: ct);

        // After the commit, not beside the writes: a request served mid-transaction reads
        // the pre-restore rows and would re-cache them for the full duration.
        foreach (var (slug, shareTokenHash) in cachedTenants)
            TenantCacheEviction.Evict(_cache, slug, shareTokenHash);

        foreach (var c in snapshot.Tenants.SelectMany(ts => ts.ConnectorConfigurations))
            InvalidateConnector(c.ConnectorName, c.TenantId);

        _logger.LogInformation("Dev snapshot import completed successfully");
        return Ok(new { success = true, tenantsImported = snapshot.Tenants.Count });
    }

    // ── Sync All ─────────────────────────────────────────────────────────

    /// <summary>
    /// Trigger a sync for every configured connector across all tenants.
    /// </summary>
    [HttpPost("sync-all")]
    public async Task<ActionResult> SyncAll(CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        _logger.LogInformation("Dev sync-all started");

        // Get all connector configurations across all tenants (need to query per-tenant with RLS)
        var tenants = await db.Tenants.AsNoTracking().ToListAsync(ct);
        var results = new List<object>();

        foreach (var tenant in tenants)
        {
            await db.PinTenantAsync(tenant.Id, ct);

            var configs = await db.ConnectorConfigurations
                .AsNoTracking()
                .Where(c => c.TenantId == tenant.Id)
                .ToListAsync(ct);

            // Each tenant's syncs run in a scope of that tenant's, so the request's own tenant
            // is left as it was.
            await using var tenantScope = TenantJobScope.Open(
                HttpContext.RequestServices,
                new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, tenant.IsActive, tenant.IsDemo),
                "service:dev-sync-all");
            var syncService = tenantScope.ServiceProvider.GetRequiredService<IConnectorSyncService>();

            foreach (var config in configs)
            {
                try
                {
                    var request = new SyncRequest();
                    var result = await syncService.TriggerSyncAsync(
                        config.ConnectorName, request, ct);

                    results.Add(new
                    {
                        tenantSlug = tenant.Slug,
                        tenantId = tenant.Id,
                        connectorName = config.ConnectorName,
                        connectorConfigId = config.Id,
                        success = result.Success,
                        alreadyRunning = result.AlreadyRunning,
                        message = result.Message,
                        itemsSynced = result.ItemsSynced,
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Sync failed for connector {ConnectorName} in tenant {TenantSlug}",
                        config.ConnectorName, tenant.Slug);

                    results.Add(new
                    {
                        tenantSlug = tenant.Slug,
                        tenantId = tenant.Id,
                        connectorName = config.ConnectorName,
                        connectorConfigId = config.Id,
                        success = false,
                        message = ex.Message,
                        itemsSynced = 0,
                    });
                }
            }
        }

        _logger.LogInformation("Dev sync-all completed: {Count} connectors synced", results.Count);
        return Ok(new { results });
    }

    // ── Tenant listing ─────────────────────────────────────────────────────

    /// <summary>
    /// List all tenants with record counts and connector health (dev-only).
    /// Used by the Aspire dashboard "List Tenants" command.
    /// </summary>
    [HttpGet("tenants")]
    public async Task<ActionResult<List<DevTenantSummaryDto>>> ListTenants(CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var tenants = await db.Tenants.AsNoTracking().ToListAsync(ct);
        var summaries = new List<DevTenantSummaryDto>();

        foreach (var tenant in tenants)
        {
            await db.PinTenantAsync(tenant.Id, ct);

            var entryCount = (long)await db.SensorGlucose.CountAsync(ct)
                + await db.MeterGlucose.CountAsync(ct)
                + await db.Calibrations.CountAsync(ct);
            var treatmentCount = (long)await db.Boluses.CountAsync(ct)
                + await db.CarbIntakes.CountAsync(ct)
                + await db.BGChecks.CountAsync(ct)
                + await db.Notes.CountAsync(ct)
                + await db.DeviceEvents.CountAsync(ct)
                + await db.TempBasals.CountAsync(ct)
                + await db.BolusCalculations.CountAsync(ct);
            var deviceStatusCount = await db.ApsSnapshots.LongCountAsync(ct);
            var profileCount = await db.TherapySettings.CountAsync(ct);
            var memberCount = await db.TenantMembers
                .Where(m => m.TenantId == tenant.Id)
                .CountAsync(ct);

            var connectors = await db.ConnectorConfigurations
                .Where(c => c.TenantId == tenant.Id)
                .Select(c => new DevConnectorSummaryDto(
                    c.ConnectorName,
                    c.IsHealthy,
                    c.LastSuccessfulSync,
                    c.LastErrorMessage,
                    c.LastErrorReason))
                .ToListAsync(ct);

            var latestEntry = await db.SensorGlucose
                .OrderByDescending(e => e.Timestamp)
                .Select(e => (DateTime?)e.Timestamp)
                .FirstOrDefaultAsync(ct);

            summaries.Add(new DevTenantSummaryDto(
                tenant.Id,
                tenant.Slug,
                tenant.DisplayName,
                tenant.IsActive,
                tenant.SysCreatedAt,
                entryCount,
                treatmentCount,
                deviceStatusCount,
                profileCount,
                memberCount,
                latestEntry,
                connectors));
        }

        return Ok(summaries);
    }

    // ── Tenant creation ────────────────────────────────────────────────────

    /// <summary>
    /// Create a new tenant without authentication (dev-only).
    /// Used by the Aspire dashboard "Create Tenant" command.
    /// </summary>
    [HttpPost("tenants")]
    public async Task<ActionResult<TenantCreatedDto>> CreateTenant(
        [FromBody] DevCreateTenantRequest request, CancellationToken ct)
    {
        _logger.LogInformation("Dev tenant creation: slug={Slug}, displayName={DisplayName}",
            request.Slug, request.DisplayName);

        var validation = await _tenantService.ValidateSlugAsync(request.Slug, ct);
        if (!validation.IsValid)
            return await SlugRejectionAsync(request.Slug, validation.Message, allowReserved: false, ct);

        var result = await _tenantService.CreateWithoutOwnerAsync(
            request.Slug, request.DisplayName, ct: ct);

        _logger.LogInformation("Dev tenant created: {TenantId} ({Slug})", result.Id, result.Slug);
        return Created($"/api/v4/admin/tenants/{result.Id}", result);
    }

    // ── Tenant deletion / reset ──────────────────────────────────────────────

    /// <summary>
    /// Delete a tenant and all associated data without authentication (dev-only).
    /// </summary>
    [HttpDelete("tenants/{id:guid}")]
    public async Task<ActionResult> DeleteTenant(Guid id, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var tenant = await db.Tenants.FindAsync([id], ct);
        if (tenant is null)
            return NotFound(new { error = $"Tenant {id} not found" });

        _logger.LogInformation("Dev tenant deletion: {TenantId}", id);
        await _tenantService.DeleteAsync(id, ct);
        _logger.LogInformation("Dev tenant deleted: {TenantId}", id);
        return NoContent();
    }

    // ── Scoped snapshot import ────────────────────────────────────────────────

    /// <summary>
    /// Import a tenant snapshot into the tenant named on the route, which need not be the tenant
    /// the snapshot was exported from. Upserts referenced subjects and passkeys without
    /// affecting other tenants.
    /// </summary>
    /// <remarks>
    /// Roles, memberships, member-role links, OAuth clients and connector configurations are
    /// re-keyed on insert, so the same snapshot can be imported into several tenants. A
    /// membership's invite link is kept only when that invite exists in the route tenant.
    /// Creation and update timestamps do not round-trip; see <see cref="ImportSnapshot"/>.
    /// </remarks>
    [HttpPost("tenants/{id:guid}/import-snapshot")]
    [ErrorEnvelope]
    public async Task<ActionResult> ImportScopedSnapshot(
        Guid id,
        [FromBody] TenantSnapshotDto snapshot,
        CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var tenant = await db.Tenants.FindAsync([id], ct);
        if (tenant is null)
            return NotFound(new { error = $"Tenant {id} not found" });

        var snapshotMemberIds = snapshot.Members.Select(m => m.Id).ToHashSet();
        var snapshotRoleIds = snapshot.Roles.Select(r => r.Id).ToHashSet();
        if (snapshot.MemberRoles.Any(mr =>
                !snapshotMemberIds.Contains(mr.TenantMemberId) || !snapshotRoleIds.Contains(mr.TenantRoleId)))
            return BadRequest(new { error = "Snapshot has member-role links to members or roles it does not contain" });

        _logger.LogInformation(
            "Scoped snapshot import for tenant {Slug} ({TenantId}): {Roles} roles, {Members} members, {OAuthClients} OAuth clients, {Connectors} connectors",
            tenant.Slug, id, snapshot.Roles.Count, snapshot.Members.Count,
            snapshot.OAuthClients.Count, snapshot.ConnectorConfigurations.Count);

        await db.ExecuteInTransactionAsync(async token =>
        {
            // Phase 1: Clean existing scoped data for this tenant
            await db.PinTenantAsync(id, token);

            await DevSnapshotMemberships.LockMembersAsync(db, [id], snapshot.Members.Select(m => (id, m.SubjectId)), token);
            await DevSnapshotMemberships.RemoveMembersOfTenantAsync(db, id, token);

            var existingRoles = await db.TenantRoles.Where(r => r.TenantId == id).ToListAsync(token);
            db.TenantRoles.RemoveRange(existingRoles);

            var existingOAuthClients = await db.OAuthClients.Where(c => c.TenantId == id).ToListAsync(token);
            db.OAuthClients.RemoveRange(existingOAuthClients);

            var existingConnectorConfigs = await db.ConnectorConfigurations.Where(c => c.TenantId == id).ToListAsync(token);
            db.ConnectorConfigurations.RemoveRange(existingConnectorConfigs);

            await db.SaveChangesAsync(token);

            // Phase 2: Upsert subjects and passkeys referenced by this tenant. Subjects are
            // updated in place: deleting one cascades to its memberships in every other tenant.
            var subjectIds = snapshot.Subjects.Select(s => s.Id).Distinct().ToList();
            var passkeyIds = snapshot.PasskeyCredentials.Select(p => p.Id).Distinct().ToList();

            var existingPasskeys = await db.PasskeyCredentials.Where(p => passkeyIds.Contains(p.Id)).ToListAsync(token);
            db.PasskeyCredentials.RemoveRange(existingPasskeys);
            await db.SaveChangesAsync(token);

            var existingSubjects = await db.Subjects
                .Where(s => subjectIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, token);

            var addedSubjectIds = new HashSet<Guid>();
            foreach (var s in snapshot.Subjects)
            {
                if (!addedSubjectIds.Add(s.Id)) continue;
                if (!existingSubjects.TryGetValue(s.Id, out var subject))
                {
                    subject = new() { Id = s.Id };
                    db.Subjects.Add(subject);
                }

                subject.Name = s.Name;
                subject.Username = s.Username;
                subject.SetEmail(s.Email);
                subject.Notes = s.Notes;
                subject.IsActive = s.IsActive;
                subject.IsSystemSubject = s.IsSystemSubject;
                subject.LastLoginAt = s.LastLoginAt;
                subject.OriginalId = s.OriginalId;
                subject.PreferredLanguage = s.PreferredLanguage;
                subject.ApprovalStatus = s.ApprovalStatus;
                subject.AccessRequestMessage = s.AccessRequestMessage;
                subject.IsPlatformAdmin = s.IsPlatformAdmin;
            }
            await db.SaveChangesAsync(token);

            var addedPasskeyIds = new HashSet<Guid>();
            foreach (var p in snapshot.PasskeyCredentials)
            {
                if (!addedPasskeyIds.Add(p.Id)) continue;
                db.PasskeyCredentials.Add(new()
                {
                    Id = p.Id,
                    SubjectId = p.SubjectId,
                    CredentialId = Convert.FromBase64String(p.CredentialId),
                    PublicKey = Convert.FromBase64String(p.PublicKey),
                    SignCount = p.SignCount,
                    Transports = p.Transports,
                    Label = p.Label,
                    CreatedAt = p.CreatedAt,
                    LastUsedAt = p.LastUsedAt,
                    AaGuid = p.AaGuid,
                });
            }
            await db.SaveChangesAsync(token);

            // Phase 3: Insert scoped data under the route tenant. The primary keys of these
            // tables are global while the rows are per-tenant, so every row gets a fresh id
            // and the member-role links are re-pointed through the maps.
            var roleIds = new Dictionary<Guid, Guid>();
            var newRoleIdsBySlug = new Dictionary<string, Guid>();
            foreach (var r in snapshot.Roles)
            {
                var newId = Guid.CreateVersion7();
                roleIds[r.Id] = newId;
                newRoleIdsBySlug[r.Slug] = newId;
                db.TenantRoles.Add(new()
                {
                    Id = newId,
                    TenantId = id,
                    Name = r.Name,
                    Slug = r.Slug,
                    Description = r.Description,
                    Permissions = r.Permissions,
                    IsSystem = r.IsSystem,
                });
            }

            // Invites are not in the snapshot and survive Phase 1, but their RoleIds carry no FK
            // and name the roles Phase 1 deleted, which the snapshot's role ids need not match.
            // They are re-pointed by slug, unique per tenant; a role absent from the snapshot
            // no longer exists and is dropped from the invite.
            var deletedToNewRoleIds = existingRoles
                .Where(r => newRoleIdsBySlug.ContainsKey(r.Slug))
                .ToDictionary(r => r.Id, r => newRoleIdsBySlug[r.Slug]);
            var targetInvites = await db.MemberInvites.Where(i => i.TenantId == id).ToListAsync(token);
            foreach (var invite in targetInvites)
                invite.RoleIds = invite.RoleIds
                    .Where(deletedToNewRoleIds.ContainsKey)
                    .Select(r => deletedToNewRoleIds[r])
                    .ToList();

            var inviteIds = snapshot.Members
                .Where(m => m.CreatedFromInviteId.HasValue)
                .Select(m => m.CreatedFromInviteId!.Value)
                .Distinct()
                .ToList();
            var survivingInviteIds = (await db.MemberInvites
                .Where(i => i.TenantId == id && inviteIds.Contains(i.Id))
                .Select(i => i.Id)
                .ToListAsync(token)).ToHashSet();

            foreach (var m in snapshot.Members)
            {
                await DevSnapshotMemberships.RestoreAsync(
                    db,
                    new()
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = id,
                        SubjectId = m.SubjectId,
                        Label = m.Label,
                        LastUsedAt = m.LastUsedAt,
                        LastUsedIp = m.LastUsedIp,
                        LastUsedUserAgent = m.LastUsedUserAgent,
                        PausedAt = m.PausedAt,
                    },
                    new MembershipGrant(
                        snapshot.MemberRoles.Where(mr => mr.TenantMemberId == m.Id).Select(mr => roleIds[mr.TenantRoleId]).ToList(),
                        m.DirectPermissions, m.LimitTo24Hours, AccessEndsAt: null),
                    m.CreatedFromInviteId is { } inviteId && survivingInviteIds.Contains(inviteId) ? inviteId : null,
                    token);
            }

            foreach (var c in snapshot.OAuthClients)
            {
                db.OAuthClients.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = id,
                    ClientId = c.ClientId,
                    SoftwareId = c.SoftwareId,
                    ClientName = c.ClientName,
                    ClientUri = c.ClientUri,
                    LogoUri = c.LogoUri,
                    CreatedFromIp = c.CreatedFromIp,
                    DisplayName = c.DisplayName,
                    IsKnown = c.IsKnown,
                    RedirectUris = c.RedirectUris,
                });
            }

            foreach (var c in snapshot.ConnectorConfigurations)
            {
                var secretsJson = "{}";
                if (c.SecretsPlaintext is { Count: > 0 })
                {
                    if (_encryption.IsConfigured)
                    {
                        var encrypted = _encryption.EncryptSecrets(c.SecretsPlaintext);
                        secretsJson = JsonSerializer.Serialize(encrypted, JsonOptions);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Encryption not configured; skipping secret encryption for connector {Name}",
                            c.ConnectorName);
                    }
                }

                using var configuration = JsonDocument.Parse(c.ConfigurationJson);
                var (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(
                    _encryption, ConnectorAddresses.Of(c.ConnectorName), configuration);
                db.ConnectorConfigurations.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = id,
                    ConnectorName = c.ConnectorName,
                    ConfigurationJson = configurationJson,
                    EncryptedAddressesJson = encryptedAddressesJson,
                    SecretsJson = secretsJson,
                    SchemaVersion = c.SchemaVersion,
                    ModifiedBy = c.ModifiedBy,
                    LastSyncAttempt = c.LastSyncAttempt,
                    LastSuccessfulSync = c.LastSuccessfulSync,
                    LastErrorMessage = c.LastErrorMessage,
                    LastErrorReason = c.LastErrorReason,
                    LastErrorRead = c.LastErrorRead,
                    LastErrorReadStatus = c.LastErrorReadStatus,
                    LastErrorAt = c.LastErrorAt,
                    IsHealthy = c.IsHealthy,
                });
            }

            await db.SaveChangesAsync(token);
        }, ct);

        foreach (var c in snapshot.ConnectorConfigurations)
            InvalidateConnector(c.ConnectorName, id);

        _logger.LogInformation("Scoped snapshot import completed for tenant {Slug}", tenant.Slug);
        return Ok(new { success = true });
    }

    // ── Seed Tenant (E2E test bootstrap) ────────────────────────────────

    /// <summary>
    /// Create a tenant, owner subject, synthetic passkey, owner membership, and a session
    /// in one call. The synthetic passkey satisfies the TenantSetupMiddleware credential
    /// check so the returned session can immediately call tenant APIs.
    /// Subjects from the committed dev identity fixture (docs/seed/dev-identities.json)
    /// are added as additional owners, so a developer's real passkey signs in too.
    /// With sampleData: true the tenant is populated with realistic history across
    /// the board — glucose/treatments, device changes, sleep, heart rate, steps,
    /// consumable trackers, and alert rules with alarm history — making the
    /// returned loginLink a browser tab with visible data on every dashboard.
    /// Used by E2E tests and headless dev tooling to bypass passkey/OIDC ceremonies.
    /// </summary>
    [HttpPost("seed-tenant")]
    public async Task<ActionResult<DevSeedTenantResponse>> SeedTenant(
        [FromBody] DevSeedTenantRequest request,
        [FromServices] ISessionService sessionService,
        [FromServices] ISubjectService subjectService,
        [FromServices] IConfiguration configuration,
        [FromServices] IOptions<BaseDomainOptions> baseDomainOptions,
        CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var slug = request.Slug ?? string.Empty;
        _logger.LogInformation("Dev seed-tenant: slug={Slug}", LogText.Sanitize(slug));

        // `dev` (the AppHost's auto-seeded tenant) and `test` are reserved for production subdomains.
        var validation = await _tenantService.ValidateSlugAsync(slug, allowReserved: true, ct);
        if (!validation.IsValid)
            return await SlugRejectionAsync(slug, validation.Message, allowReserved: true, ct);

        // 1. Tenant (seeds roles, public subject)
        var tenant = await _tenantService.CreateWithoutOwnerAsync(
            slug, request.DisplayName, ct: ct);

        // 2. Owner subject
        var subjectResult = await CreateUserAsync(subjectService, request.OwnerUsername);

        // 3. Synthetic passkey credential. TenantSetupMiddleware returns 503 until a
        // member holds a passkey or OIDC identity, so without this the session issued
        // below cannot call any tenant API. The credential is fake bytes — it can never
        // complete a WebAuthn assertion — it exists only to mark setup as complete.
        db.PasskeyCredentials.Add(new()
        {
            Id = Guid.CreateVersion7(),
            SubjectId = subjectResult.Subject.Id,
            CredentialId = Encoding.UTF8.GetBytes($"dev-seed-{subjectResult.Subject.Id:N}"),
            PublicKey = Encoding.UTF8.GetBytes($"dev-seed-pk-{subjectResult.Subject.Id:N}"),
            SignCount = 0,
            Label = "dev-seed (synthetic)",
        });
        await db.SaveChangesAsync(ct);

        // 4. Owner membership with full permissions
        await db.PinTenantAsync(tenant.Id, ct);
        var ownerRole = await db.TenantRoles
            .Where(r => r.TenantId == tenant.Id && r.IsSystem && r.Slug == RoleSeeds.Owner)
            .FirstAsync(ct);

        await EnsureMemberAsync(tenant.Id, subjectResult.Subject.Id, [ownerRole.Id], label: null, ct);

        // 5. Dev identity fixture subjects as additional owners: their real
        // passkeys (re-seeded from docs/seed/dev-identities.json) can then sign
        // in to this tenant with the developer's actual authenticator.
        var fixtureSubjectIds = await DevIdentityFixtureSeeder.SeedAsync(
            _subjects, _passkeys, configuration, _time, _logger, ct);
        foreach (var fixtureSubjectId in fixtureSubjectIds)
        {
            if (fixtureSubjectId == subjectResult.Subject.Id)
                continue;
            await EnsureMemberAsync(tenant.Id, fixtureSubjectId, [ownerRole.Id], "dev fixture", ct);
        }

        // 6. Mark onboarding complete. The web layout redirects every page to
        // /setup until Tenant.OnboardingCompletedAt is set; a seeded dev tenant
        // has nothing left to onboard.
        var tenantEntity = await db.Tenants.FirstAsync(t => t.Id == tenant.Id, ct);
        tenantEntity.OnboardingCompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        // 7. Sample data
        SampleDataSeedResult? seeded = null;
        if (request.SampleData)
        {
            seeded = await SampleDataSeeder.SeedInTenantScopeAsync(
                HttpContext.RequestServices,
                new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, tenant.IsActive, tenantEntity.IsDemo),
                request.SampleDataDays,
                subjectResult.Subject.Id,
                ct: ct);
        }

        // 8. Session
        var sessionContext = new SessionContext(
            DeviceDescription: "e2e-test",
            IpAddress: "127.0.0.1",
            UserAgent: "Nocturne.E2E.Tests");
        var tokens = await sessionService.IssueSessionAsync(
            subjectResult.Subject.Id, sessionContext, ct);

        var url = baseDomainOptions.Value.TenantOrigin(tenant.Slug);
        var loginLink = LoginLink(url);

        return Ok(new DevSeedTenantResponse(
            tenant.Id,
            subjectResult.Subject.Id,
            tokens.AccessToken,
            tokens.RefreshToken,
            tokens.ExpiresInSeconds,
            url,
            loginLink,
            seeded?.Entries ?? 0,
            seeded?.Treatments ?? 0,
            seeded?.SleepSessions ?? 0,
            seeded));
    }

    /// <param name="tenantOrigin">The address of the tenant; null, which gives no link, when the API has no base domain.</param>
    /// <param name="username">The member the link signs in as; the tenant's first owner when null.</param>
    internal static string? LoginLink(string? tenantOrigin, string? username = null)
    {
        if (tenantOrigin is null)
            return null;
        var member = username is null ? "" : $"&username={Uri.EscapeDataString(username)}";
        return $"{tenantOrigin}/api/v4/dev-only/auth/login?redirect=%2F{member}";
    }

    // ── Members ─────────────────────────────────────────────────────────────

    private const int MaxUsernameLength = 100;

    /// <summary>
    /// Add a new user to a tenant with one of its roles, by the role's slug, to test what a second member sees and may
    /// do. The user has no credential: sign in as them with the login link, or with <c>POST dev-only/auth/login</c> and
    /// the username. 409 when a member of the tenant has the username, which that login picks a member by.
    /// </summary>
    [HttpPost("tenants/{id:guid}/members")]
    [ErrorEnvelope]
    public async Task<ActionResult<DevAddMemberResponse>> AddMember(
        Guid id,
        [FromBody] DevAddMemberRequest request,
        [FromServices] ISubjectService subjectService,
        [FromServices] ITenantRoleService roleService,
        [FromServices] IOptions<BaseDomainOptions> baseDomainOptions,
        CancellationToken ct)
    {
        var username = request.Username?.Trim();
        if (string.IsNullOrEmpty(username) || username.Length > MaxUsernameLength)
            return this.BadRequestProblem($"Send a username of 1 to {MaxUsernameLength} characters.");

        await using var db = await _contexts.CreateAsync(ct);
        var tenant = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is null)
            return Problem(detail: $"Tenant {id} not found.", statusCode: StatusCodes.Status404NotFound);

        var roles = await roleService.GetRolesAsync(tenant.Id, [Scope.FullAccess], ct);
        var role = roles.FirstOrDefault(r => string.Equals(r.Slug, request.Role, StringComparison.OrdinalIgnoreCase));
        if (role is null)
            return this.BadRequestProblem(
                $"No role '{request.Role}' on tenant '{tenant.Slug}'. Its roles: {string.Join(", ", roles.Select(r => r.Slug))}.");

        var candidates = DevTenantMemberSelection.Candidates(await _members.ListMembersAsync(tenant.Id, ct));
        if (DevTenantMemberSelection.FindByUsername(candidates, username) is not null)
            return Problem(
                detail: $"Tenant '{tenant.Slug}' already has a member '{username}'.",
                statusCode: StatusCodes.Status409Conflict);

        var subject = (await CreateUserAsync(subjectService, username)).Subject;
        await EnsureMemberAsync(tenant.Id, subject.Id, [role.Id], label: null, ct);

        return Ok(new DevAddMemberResponse(
            tenant.Id, subject.Id, username, role.Slug,
            LoginLink(baseDomainOptions.Value.TenantOrigin(tenant.Slug), username)));
    }

    // ── Sample data ─────────────────────────────────────────────────────────

    /// <summary>
    /// Populate an existing tenant with realistic sample data (oref-simulated
    /// CGM entries and treatments, device changes, sleep, heart rate, steps,
    /// trackers, and alert rules with alarm history), written through the
    /// normal ingestion services so device attribution and the v4 canonical
    /// stream are correct. Trackers are owned by the first owner-role member.
    /// </summary>
    [HttpPost("tenants/{id:guid}/seed-sample-data")]
    public async Task<ActionResult<SampleDataSeedResult>> SeedSampleData(
        Guid id,
        [FromBody] DevSeedSampleDataRequest? request,
        CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var tenant = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is null)
            return NotFound(new { error = $"Tenant {id} not found" });

        var members = await _members.ListMembersAsync(tenant.Id, ct);
        var candidates = DevTenantMemberSelection.Candidates(members);
        var owner = candidates.Count > 0
            ? DevTenantMemberSelection.PickOwnerOrFirst(candidates)
            : null;

        var seeded = await SampleDataSeeder.SeedInTenantScopeAsync(
            HttpContext.RequestServices,
            new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, tenant.IsActive, tenant.IsDemo),
            request?.Days ?? 7,
            owner?.SubjectId,
            ct: ct);

        return Ok(seeded);
    }

    // ── Recovery mode ───────────────────────────────────────────────────────

    /// <summary>
    /// Put a tenant into recovery mode in one call: strips the target subject's
    /// credentials (passkeys and OIDC identities — a global operation, so a
    /// fixture subject shared with other tenants loses them everywhere until the
    /// next startup re-seed) and, if no other credentialed member remains,
    /// creates a synthetic "keeper" member so the tenant reports
    /// recovery_mode_active instead of setup_required. Defaults to the first
    /// owner-role member. <c>recoveryMode</c> in the answer is what the setup gate
    /// then reads (<see cref="ITenantMembershipRepository.ReadSetupGateAsync"/>): a
    /// target that is not the tenant's last member administrator who could sign in,
    /// or one a recovery link can still reach, leaves the site serving.
    /// </summary>
    [HttpPost("tenants/{id:guid}/recovery-mode")]
    public async Task<ActionResult> EnterRecoveryMode(
        Guid id,
        [FromBody] DevRecoveryModeRequest? request,
        [FromServices] ISubjectService subjectService,
        CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var tenant = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is null)
            return NotFound(new { error = $"Tenant {id} not found" });

        await db.PinTenantAsync(tenant.Id, ct);

        var members = await _members.ListMembersAsync(tenant.Id, ct);

        var candidates = DevTenantMemberSelection.Candidates(members);
        if (candidates.Count == 0)
            return BadRequest(new { error = $"Tenant '{tenant.Slug}' has no members to orphan" });

        var target = request?.SubjectId is { } subjectId
            ? candidates.FirstOrDefault(m => m.SubjectId == subjectId)
            : DevTenantMemberSelection.PickOwnerOrFirst(candidates);
        if (target is null)
            return NotFound(new { error = $"Subject {request?.SubjectId} is not a member of '{tenant.Slug}'" });

        await db.PasskeyCredentials
            .Where(c => c.SubjectId == target.SubjectId)
            .ExecuteDeleteAsync(ct);
        await db.SubjectOidcIdentities
            .Where(i => i.SubjectId == target.SubjectId)
            .ExecuteDeleteAsync(ct);

        // Recovery mode requires at least one remaining credentialed member;
        // without one the tenant reports setup_required instead.
        var otherSubjectIds = candidates
            .Where(m => m.SubjectId != target.SubjectId)
            .Select(m => m.SubjectId)
            .ToList();
        var hasCredentialedMember = await db.PasskeyCredentials
                .AnyAsync(c => otherSubjectIds.Contains(c.SubjectId), ct)
            || await db.SubjectOidcIdentities
                .AnyAsync(i => otherSubjectIds.Contains(i.SubjectId), ct);

        Guid? keeperSubjectId = null;
        if (!hasCredentialedMember)
        {
            var keeper = await CreateUserAsync(subjectService, "recovery-keeper");
            keeperSubjectId = keeper.Subject.Id;

            db.PasskeyCredentials.Add(new()
            {
                Id = Guid.CreateVersion7(),
                SubjectId = keeper.Subject.Id,
                CredentialId = Encoding.UTF8.GetBytes($"dev-seed-{keeper.Subject.Id:N}"),
                PublicKey = Encoding.UTF8.GetBytes($"dev-seed-pk-{keeper.Subject.Id:N}"),
                SignCount = 0,
                Label = "recovery keeper (synthetic)",
            });
            await db.SaveChangesAsync(ct);

            await EnsureMemberAsync(tenant.Id, keeper.Subject.Id, [], "recovery keeper", ct);
        }

        _logger.LogInformation(
            "Dev recovery-mode: orphaned subject {SubjectId} on tenant {Slug} (keeper: {Keeper})",
            target.SubjectId, tenant.Slug, keeperSubjectId);

        var gate = await _members.ReadSetupGateAsync(tenant.Id, _time.GetUtcNow().UtcDateTime, ct);

        return Ok(new
        {
            recoveryMode = gate?.RecoveryMode == true,
            orphanedSubjectId = target.SubjectId,
            keeperSubjectId,
        });
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static Task<SubjectCreationResult> CreateUserAsync(ISubjectService subjects, string name) =>
        subjects.CreateSubjectAsync(new Subject
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            Type = SubjectType.User,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
        });

    /// <summary>
    /// Seeding wants the subject to be a member, so one that already is counts as done and the
    /// result of <see cref="ITenantService.AddMemberAsync"/> is not read.
    /// </summary>
    private async Task EnsureMemberAsync(
        Guid tenantId, Guid subjectId, List<Guid> roleIds, string? label, CancellationToken ct) =>
        _ = await _tenantService.AddMemberAsync(tenantId, subjectId, roleIds, caller: null, label: label, ct: ct);

    /// <summary>
    /// 400 for a rejected slug, with up to three valid alternatives so callers
    /// (and their scripts) don't have to guess around the reserved-slug list.
    /// </summary>
    private async Task<ActionResult> SlugRejectionAsync(
        string? slug, string? message, bool allowReserved, CancellationToken ct)
    {
        var normalized = ITenantService.NormalizeSlug(slug ?? string.Empty);
        var candidates = string.IsNullOrEmpty(normalized)
            ? ["test", "sandbox", "demo2"]
            : new[]
            {
                $"{normalized}-tenant", $"{normalized}-local", $"my-{normalized}",
                $"{normalized}1", $"{normalized}2",
            };

        var suggestions = new List<string>();
        foreach (var candidate in candidates)
        {
            if (suggestions.Count >= 3)
                break;
            if ((await _tenantService.ValidateSlugAsync(candidate, allowReserved, ct)).IsValid)
                suggestions.Add(candidate);
        }

        return BadRequest(new { error = message, suggestions });
    }
}

public record DevCreateTenantRequest(string Slug, string DisplayName);

public record DevSeedTenantRequest(
    string Slug,
    string DisplayName,
    string OwnerUsername,
    bool SampleData = false,
    int SampleDataDays = 7);

public record DevSeedTenantResponse(
    Guid TenantId,
    Guid SubjectId,
    string AccessToken,
    string RefreshToken,
    int ExpiresInSeconds,
    string? Url = null,
    string? LoginLink = null,
    int EntriesSeeded = 0,
    int TreatmentsSeeded = 0,
    int SleepSessionsSeeded = 0,
    SampleDataSeedResult? Seeded = null);

public record DevSeedSampleDataRequest(int Days = 7);

/// <param name="Username">The new user's name, which no member of the tenant may have yet.</param>
/// <param name="Role">The slug of one of the tenant's roles.</param>
public record DevAddMemberRequest(string Username, string Role = RoleSeeds.Caretaker);

/// <param name="TenantId">The tenant the member was added to.</param>
/// <param name="SubjectId">The user that was created.</param>
/// <param name="Username">The user's name, without the spaces around the one sent.</param>
/// <param name="Role">The slug of the role the member has.</param>
/// <param name="LoginLink">Signs a browser in as the member; null when the API has no base domain.</param>
public record DevAddMemberResponse(Guid TenantId, Guid SubjectId, string Username, string Role, string? LoginLink);

public record DevRecoveryModeRequest(Guid? SubjectId);

public record DevTenantSummaryDto(
    Guid Id,
    string Slug,
    string DisplayName,
    bool IsActive,
    DateTime CreatedAt,
    long Entries,
    long Treatments,
    long DeviceStatuses,
    int Profiles,
    int Members,
    DateTime? LatestEntry,
    List<DevConnectorSummaryDto> Connectors);

public record DevConnectorSummaryDto(
    string Name,
    bool IsHealthy,
    DateTime? LastSuccessfulSync,
    string? LastError,
    ConnectorSyncReason? LastErrorReason);
