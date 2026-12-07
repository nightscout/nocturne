using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing the single patient record in the database.
/// </summary>
public class PatientRecordRepository : IPatientRecordRepository
{
    private readonly INocturneDbContextFactory _contextFactory;
    private readonly ILogger<PatientRecordRepository> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PatientRecordRepository"/> class.
    /// </summary>
    /// <param name="contextFactory">The tenant database context factory.</param>
    /// <param name="logger">The logger instance.</param>
    public PatientRecordRepository(
        INocturneDbContextFactory contextFactory,
        ILogger<PatientRecordRepository> logger)
    {
        _contextFactory = contextFactory;
        _logger = logger;
    }

    /// <summary>
    /// Gets the patient record.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The patient record, or null if none exists.</returns>
    public async Task<PatientRecord?> GetAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(ct);

        return entity is null ? null : PatientRecordMapper.ToDomainModel(entity);
    }

    /// <inheritdoc/>
    public async Task<PatientFacts> GetFactsAsync(bool withTherapy, CancellationToken ct)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var record = await ctx.PatientRecords.AsNoTracking()
            .Select(r => new { r.DateOfBirth, r.TakesNoInsulin })
            .FirstOrDefaultAsync(ct);
        if (!withTherapy)
            return new PatientFacts(record?.DateOfBirth, record?.TakesNoInsulin == true, null, false);

        var devices = await PatientDeviceRepository.InCurrentOrder(ctx.PatientDevices.AsNoTracking()).ToListAsync(ct);
        var insulin = await ctx.PatientInsulins.AnyAsync(i => i.IsCurrent, ct);
        return new PatientFacts(
            record?.DateOfBirth, record?.TakesNoInsulin == true, [.. devices.Select(PatientDeviceMapper.ToDomainModel)], insulin);
    }

    /// <inheritdoc/>
    public async Task<int?> GetCarbAbsorptionRateAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.PatientRecords.AsNoTracking()
            .Select(r => r.CarbAbsorptionRate)
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc/>
    public async Task SetCarbAbsorptionRateAsync(int? gramsPerHour, CancellationToken ct = default)
    {
        if (gramsPerHour is <= 0)
            throw new ArgumentException("Carbs absorbed per hour needs a value above zero.");

        await using var ctx = await _contextFactory.CreateAsync(ct);
        if (await FindOrAddAsync(ctx, add: gramsPerHour is not null, ct) is not { } entity)
            return;
        entity.CarbAbsorptionRate = gramsPerHour;
        await ctx.SaveChangesAsync(ct);
    }

    /// <inheritdoc/>
    public async Task SetTakesNoInsulinAsync(bool takesNoInsulin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        if (await FindOrAddAsync(ctx, add: takesNoInsulin, ct) is not { } entity)
            return;
        entity.TakesNoInsulin = takesNoInsulin;
        await ctx.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The tenant's record row, tracked by <paramref name="ctx"/>; when there is none, a new row added to
    /// <paramref name="ctx"/> if <paramref name="add"/>, else null. The caller saves.
    /// </summary>
    private static async Task<PatientRecordEntity?> FindOrAddAsync(NocturneDbContext ctx, bool add, CancellationToken ct)
    {
        var entity = await ctx.PatientRecords.FirstOrDefaultAsync(ct);
        if (entity is null && add)
        {
            entity = new PatientRecordEntity { Id = Guid.CreateVersion7() };
            ctx.PatientRecords.Add(entity);
        }
        return entity;
    }

    /// <summary>
    /// Gets the existing patient record or creates a new one if it doesn't exist.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The patient record.</returns>
    public async Task<PatientRecord> GetOrCreateAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = (await FindOrAddAsync(ctx, add: true, ct))!;
        if (ctx.Entry(entity).State == EntityState.Added)
        {
            _logger.LogInformation("No patient record found, creating empty record");
            await ctx.SaveChangesAsync(ct);
        }

        return PatientRecordMapper.ToDomainModel(entity);
    }

    /// <summary>
    /// Updates the patient record.
    /// </summary>
    /// <returns>The updated patient record.</returns>
    public async Task<PatientRecord> UpdateAsync(PatientRecord model, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientRecords.FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("Patient record not found");

        PatientRecordMapper.UpdateEntity(entity, model);
        await ctx.SaveChangesAsync(ct);

        return PatientRecordMapper.ToDomainModel(entity);
    }
}
