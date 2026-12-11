using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Demo;
using Nocturne.API.Services.Seeding;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Services.Demo.Services;

namespace Nocturne.API.Controllers.V4.Admin;

/// <summary>
/// Internal admin controller for demo tenant lifecycle management.
/// </summary>
/// <remarks>
/// Called by the demo background service, which authenticates with the instance key — that
/// yields the <c>platform_admin</c> role, so no caller change was needed to gate this. It was
/// previously <c>[AllowAnonymous]</c> on the assumption it was unreachable from outside; it is
/// in fact tenantless-allowed and reachable through the web app's <c>/api</c> proxy, which made
/// demo-tenant provisioning and deletion anonymous operations.
/// </remarks>
[ApiController]
[Route("api/v4/admin/demo")]
[Authorize(Roles = "platform_admin")]
[ApiExplorerSettings(IgnoreApi = true)]
public class DemoAdminController : ControllerBase
{
    private readonly ITenantService _tenantService;
    private readonly DemoTenantService _demoTenantService;
    private readonly ITenantRepository _tenants;
    private readonly IDemoDataPurge _purge;

    public DemoAdminController(
        ITenantService tenantService,
        DemoTenantService demoTenantService,
        ITenantRepository tenants,
        IDemoDataPurge purge)
    {
        _tenantService = tenantService;
        _demoTenantService = demoTenantService;
        _tenants = tenants;
        _purge = purge;
    }

    /// <summary>
    /// Idempotent provisioning: creates the demo host if it doesn't exist, then provisions its access and the demo clinic
    /// beside it (<see cref="DemoTenantService.ProvisionAsync"/>), and returns the host's state.
    /// </summary>
    [HttpPost("provision")]
    [ProducesResponseType(typeof(DemoStateDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> Provision(
        [FromServices] IMemoryCache cache,
        CancellationToken ct)
    {
        var existing = await _tenants.FindDemoTenantAsync(ct);

        if (existing is not null)
        {
            // Runs on every demo service start, so it repairs a demo left without roles, members or its
            // clinic by a reset that failed between wiping and re-seeding.
            await _demoTenantService.ProvisionAsync(existing.Id, ct);
            TenantCacheEviction.Evict(cache, existing.Slug, existing.ShareTokenHash);
            return Ok(ToDto((await _tenants.GetAsync(existing.Id, ct))!, alreadyExisted: true));
        }

        var created = await _tenantService.CreateWithoutOwnerAsync("demo", "Nocturne Demo", ct);

        // The demo flag and its config row are one tenant edit, so they land together.
        var createdTenant = (await _tenants.GetAsync(created.Id, ct))!;
        await _tenants.UpdateAsync(
            created.Id,
            _demoTenantService.TenantDefaults(createdTenant) with
            {
                IsDemo = true,
                DemoConfig = new DemoConfigEdit(Kind: DemoTenantKind.Host),
            },
            ct);

        // Open the Public subject's share grant, create the demo member visitors are signed in
        // as, and provision the clinic.
        await _demoTenantService.ProvisionAsync(created.Id, ct);

        // TenantResolutionMiddleware caches the resolved context, IsDemo included, and
        // CreateWithoutOwnerAsync may already have populated it. IsDemo gates the demo sign-in
        // endpoint and the status field the login page keys off, so without this the tenant is
        // non-demo for the cache lifetime: a login page with no passkey and no way in.
        TenantCacheEviction.Evict(cache, created.Slug);

        return Ok(ToDto((await _tenants.GetAsync(created.Id, ct))!, alreadyExisted: false));
    }

    /// <summary>
    /// Update demo tenant operational state.
    /// </summary>
    [HttpPatch("status")]
    [ProducesResponseType(typeof(DemoStateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateStatus(
        [FromBody] DemoStatusPatchDto patch,
        [FromServices] IMemoryCache cache,
        CancellationToken ct)
    {
        var tenant = await _tenants.FindDemoTenantAsync(ct);

        if (tenant is null || tenant.DemoConfig is null)
            return NotFound();

        var activeChanged = patch.IsActive.HasValue && patch.IsActive.Value != tenant.IsActive;

        await _tenants.UpdateAsync(
            tenant.Id,
            new TenantEdit(
                IsActive: patch.IsActive,
                DemoConfig: new DemoConfigEdit(patch.NextResetAt, patch.LastResetAt, NextVisitorResetAt: patch.NextVisitorResetAt)),
            ct);

        tenant = (await _tenants.GetAsync(tenant.Id, ct))!;

        // IsActive is carried on the cached tenant context, same as IsDemo — so without evicting,
        // a deactivated demo keeps being served for the cache lifetime.
        if (activeChanged)
            TenantCacheEviction.Evict(cache, tenant.Slug, tenant.ShareTokenHash);

        return Ok(ToDto(tenant, alreadyExisted: true));
    }

    /// <summary>
    /// Get demo tenant current state.
    /// </summary>
    [HttpGet("status")]
    [ProducesResponseType(typeof(DemoStateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStatus(CancellationToken ct)
    {
        var tenant = await _tenants.FindDemoTenantAsync(ct);

        if (tenant is null)
            return NotFound();

        return Ok(ToDto(tenant, alreadyExisted: true));
    }

    /// <summary>
    /// Deletes all demo entries (sensor glucose, meter glucose, calibrations) for the demo tenant.
    /// </summary>
    [HttpDelete("entries")]
    [ProducesResponseType(typeof(DemoDeleteResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteEntries(CancellationToken ct)
    {
        var tenant = await FindDemoTenantAsync(ct);
        if (tenant is null)
            return NotFound();

        var deleted = await _purge.PurgeEntriesAsync(TenantContextOf(tenant), ct);
        return Ok(new DemoDeleteResultDto(deleted));
    }

    /// <summary>
    /// Deletes all demo treatments (boluses, carbs, BG checks, notes, device events, bolus calculations, temp basals, state spans, APS snapshots) for the demo tenant.
    /// </summary>
    [HttpDelete("treatments")]
    [ProducesResponseType(typeof(DemoDeleteResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteTreatments(CancellationToken ct)
    {
        var tenant = await FindDemoTenantAsync(ct);
        if (tenant is null)
            return NotFound();

        var deleted = await _purge.PurgeTreatmentsAsync(TenantContextOf(tenant), ct);
        return Ok(new DemoDeleteResultDto(deleted));
    }

    /// <summary>
    /// Resets the whole demo to a freshly provisioned state (<see cref="DemoTenantService.ResetAsync"/>). Called by the
    /// demo background service before each regenerate.
    /// </summary>
    [HttpPost("reset")]
    [ProducesResponseType(typeof(DemoResetResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Reset(CancellationToken ct)
    {
        var tenantId = await _demoTenantService.ResetAsync(ct);
        if (tenantId is null)
            return NotFound();

        return Ok(new DemoResetResultDto(tenantId.Value));
    }

    /// <summary>
    /// Returns the clinic persona's saved views and flag rules, and each clinic person's goals, to their seeds
    /// (<see cref="DemoTenantService.ResetVisitorStateAsync"/>). Called by the demo background service on its visitor
    /// reset schedule.
    /// </summary>
    [HttpPost("visitor-reset")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResetVisitorState(CancellationToken ct) =>
        await _demoTenantService.ResetVisitorStateAsync(ct) ? NoContent() : NotFound();

    /// <summary>
    /// Requests the seed of the demo tenant's full sample set over <see cref="DemoSeedExtrasDto.Days"/> days
    /// (<see cref="DemoSampleSeedJob"/>), and answers before it runs; <see cref="SeedStatus"/> follows it. The seed
    /// writes glucose, treatments, device status, therapy profile, device changes, sleep, activity, trackers, alert
    /// rules with alarm history and notifications, foods, state spans, patient record, body weight, timezone
    /// timeline, clock face and a DND example. Called by the demo background service after each reset that
    /// succeeded. Per-user types are owned by the tenant's Public subject, which anonymous visitors browse as. With
    /// <see cref="DemoSeedExtrasDto.Person"/>, seeds that person of the demo clinic from their archetype instead,
    /// once: a person who already holds a sample timeline is left as the live feed has carried it on.
    /// </summary>
    [HttpPost("seed-extras")]
    [ProducesResponseType(typeof(DemoSeedStatusDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SeedExtras(
        [FromBody] DemoSeedExtrasDto? request,
        [FromServices] IJobLedger ledger,
        CancellationToken ct)
    {
        if (await FindSeededTenantAsync(request?.Person, ct) is not { } tenant)
            return NotFound();

        var days = Math.Clamp(request?.Days ?? 7, 1, SampleDataSeeder.MaxDays);
        await _tenants.UpdateAsync(tenant.Id, new TenantEdit(DemoConfig: new DemoConfigEdit(BackfillDays: days)), ct);
        await ledger.RequestAsync(DemoSampleSeedJob.JobName, tenant.Id, ct);
        return Accepted(StatusOf(await ledger.FindAsync(DemoSampleSeedJob.JobName, tenant.Id, ct)));
    }

    /// <summary>
    /// The state of the demo tenant's seed (<see cref="SeedExtras"/>), or of the demo clinic person
    /// <paramref name="person"/> names.
    /// </summary>
    [HttpGet("seed-status")]
    [ProducesResponseType(typeof(DemoSeedStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SeedStatus(
        [FromQuery] string? person,
        [FromServices] IJobLedger ledger,
        CancellationToken ct)
    {
        if (await FindSeededTenantAsync(person, ct) is not { } tenant)
            return NotFound();

        return Ok(StatusOf(await ledger.FindAsync(DemoSampleSeedJob.JobName, tenant.Id, ct)));
    }

    /// <summary>The demo host, or the demo clinic person <paramref name="person"/> names; null when there is none.</summary>
    private async Task<TenantRecord?> FindSeededTenantAsync(string? person, CancellationToken ct)
    {
        var host = await FindDemoTenantAsync(ct);
        if (host is null || person is null)
            return host;

        var clinicPerson = DemoClinic.People.FirstOrDefault(p => p.Key == person);
        if (clinicPerson is null || DemoArchetypes.Find(clinicPerson.Key) is null)
            return null;

        var tenant = await _tenants.FindBySlugAsync(DemoClinic.SlugOf(host.Slug, clinicPerson), ct);
        return tenant is { IsDemo: true, DemoConfig.Kind: DemoTenantKind.Person } ? tenant : null;
    }

    private static DemoSeedStatusDto StatusOf(JobLedgerEntry? row) =>
        new(
            row?.NextDueAt is not null,
            row is { NextDueAt: null, Attempts: > 0 },
            row?.Attempts ?? 0,
            row?.LastError,
            row?.LastCompletedAt);

    private Task<TenantRecord?> FindDemoTenantAsync(CancellationToken ct) => _tenants.FindDemoTenantAsync(ct);

    private static TenantContext TenantContextOf(TenantRecord tenant) =>
        new(tenant.Id, tenant.Slug, tenant.DisplayName, tenant.IsActive, tenant.IsDemo);

    private static DemoStateDto ToDto(TenantRecord tenant, bool alreadyExisted) => new(
        TenantId: tenant.Id,
        Slug: tenant.Slug,
        IsActive: tenant.IsActive,
        NextResetAt: tenant.DemoConfig?.NextResetAt,
        LastResetAt: tenant.DemoConfig?.LastResetAt,
        AccessMode: tenant.DemoConfig?.AccessMode ?? "open",
        BackfillDays: tenant.DemoConfig?.BackfillDays ?? 90,
        IntervalMinutes: tenant.DemoConfig?.IntervalMinutes ?? 5,
        ResetIntervalMinutes: tenant.DemoConfig?.ResetIntervalMinutes ?? 0,
        NextVisitorResetAt: tenant.DemoConfig?.NextVisitorResetAt,
        AlreadyExisted: alreadyExisted);
}

public record DemoStateDto(
    Guid TenantId,
    string Slug,
    bool IsActive,
    DateTime? NextResetAt,
    DateTime? LastResetAt,
    string AccessMode,
    int BackfillDays,
    int IntervalMinutes,
    int ResetIntervalMinutes,
    DateTime? NextVisitorResetAt,
    bool AlreadyExisted);

public record DemoDeleteResultDto(long DeletedCount);

public record DemoResetResultDto(Guid TenantId);

/// <param name="Days">The days of history to seed, held to 1 through 365.</param>
/// <param name="Person">The <see cref="DemoClinicPerson.Key"/> of the demo clinic person to seed; null for the demo host.</param>
public record DemoSeedExtrasDto(int Days = 7, string? Person = null);

/// <summary>Where a demo tenant's seed (<see cref="DemoSampleSeedJob"/>) stands.</summary>
/// <param name="Pending">
/// Whether a seed is still to run or running; false once it finished or was given up, and when none was requested or
/// a reset deleted its row, which <paramref name="GaveUp"/> and <paramref name="LastCompletedAt"/> tell apart.
/// </param>
/// <param name="GaveUp">
/// Whether the job gave the seed up after <see cref="DemoClinic.SeedAttempts"/> failed runs. The seed failed and the
/// tenant holds part of a history at most; <paramref name="LastError"/> says why.
/// </param>
/// <param name="Attempts">How many runs in a row have failed; the job tries again after each until it gives up.</param>
/// <param name="LastError">The last failed run's error.</param>
/// <param name="LastCompletedAt">
/// When a seed last finished; null while the tenant has no seed row. A given-up seed keeps the time of the last seed
/// that finished before it, so this alone does not mean the latest seed finished.
/// </param>
public record DemoSeedStatusDto(bool Pending, bool GaveUp, int Attempts, string? LastError, DateTimeOffset? LastCompletedAt);
