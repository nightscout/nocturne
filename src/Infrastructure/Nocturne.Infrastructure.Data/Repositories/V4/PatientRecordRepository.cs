using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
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
    private readonly IRecordChangePublisher? _changes;

    /// <summary>
    /// Initializes a new instance of the <see cref="PatientRecordRepository"/> class.
    /// </summary>
    /// <param name="contextFactory">The tenant database context factory.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="changes">Announces a change of the patient's timezone.</param>
    public PatientRecordRepository(
        INocturneDbContextFactory contextFactory,
        ILogger<PatientRecordRepository> logger,
        IRecordChangePublisher? changes = null)
    {
        _contextFactory = contextFactory;
        _logger = logger;
        _changes = changes;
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
    public Task<int?> GetCarbAbsorptionRateAsync(CancellationToken ct = default) =>
        HistoryReadWindow.HeldAsync(this, "carb absorption rate", async () =>
        {
            await using var ctx = await _contextFactory.CreateAsync(ct);
            return await ctx.PatientRecords.AsNoTracking()
                .Select(r => r.CarbAbsorptionRate)
                .FirstOrDefaultAsync(ct);
        });

    /// <inheritdoc/>
    public async Task SetCarbAbsorptionRateAsync(int? gramsPerHour, CancellationToken ct = default)
    {
        if (gramsPerHour is <= 0)
            throw new InputRefusedException("Carbs absorbed per hour needs a value above zero.");

        await ChangeAsync(add: gramsPerHour is not null, e => e.CarbAbsorptionRate = gramsPerHour, ct);
    }

    /// <inheritdoc/>
    public async Task<DiabetesPopulation?> GetChosenTargetGroupAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.PatientRecords.AsNoTracking()
            .Select(r => r.TargetGroup)
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<DiabetesPopulation> GetTargetPopulationAsync(CancellationToken ct = default) =>
        await GetChosenTargetGroupAsync(ct) ?? TargetGroups.Default;

    /// <inheritdoc/>
    public async Task SetTargetGroupAsync(DiabetesPopulation? group, CancellationToken ct = default)
    {
        if (group is { } chosen && !TargetGroups.Choices.Contains(chosen))
            throw new InputRefusedException("The target group is not one a person can choose.");

        await ChangeAsync(add: group is not null, e => e.TargetGroup = group, ct);
    }

    /// <inheritdoc/>
    public async Task SetTakesNoInsulinAsync(bool takesNoInsulin, CancellationToken ct = default)
    {
        await ChangeAsync(add: takesNoInsulin, e => e.TakesNoInsulin = takesNoInsulin, ct);
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the tenant's record row and saves it. When there is no row, one is
    /// added if <paramref name="add"/>, else nothing is written and the result is null. A writer that loses
    /// the one-live-row index to a concurrent first writer applies its change once to the row that writer added.
    /// </summary>
    private async Task<PatientRecord?> ChangeAsync(bool add, Action<PatientRecordEntity> change, CancellationToken ct)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientRecords.FirstOrDefaultAsync(ct);
        var created = entity is null;
        if (entity is null)
        {
            if (!add)
                return null;
            entity = new PatientRecordEntity { Id = Guid.CreateVersion7() };
            ctx.PatientRecords.Add(entity);
        }

        change(entity);
        try
        {
            await ctx.SaveChangesAsync(ct);
            if (created)
                _logger.LogInformation("No patient record found, created one");
            return PatientRecordMapper.ToDomainModel(entity);
        }
        catch (DbUpdateException ex) when (created && ex.IsUniqueViolation())
        {
            // A concurrent first writer added the row; the change is applied to it below.
        }

        await using var winner = await _contextFactory.CreateAsync(ct);
        var stored = await winner.PatientRecords.FirstAsync(ct);
        change(stored);
        await winner.SaveChangesAsync(ct);
        return PatientRecordMapper.ToDomainModel(stored);
    }

    /// <summary>
    /// Gets the existing patient record or creates a new one if it doesn't exist.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The patient record.</returns>
    public async Task<PatientRecord> GetOrCreateAsync(CancellationToken ct = default) =>
        (await ChangeAsync(add: true, _ => { }, ct))!;

    /// <summary>
    /// Updates the patient record. A change of its timezone is announced as a <see cref="PatientRecord"/> write
    /// after the commit; a null and an empty timezone are the same "none", and a save that leaves it announces nothing.
    /// </summary>
    /// <returns>The updated patient record.</returns>
    public async Task<PatientRecord> UpdateAsync(PatientRecord model, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientRecords.FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("Patient record not found");

        var storedTimezone = entity.Timezone;
        PatientRecordMapper.UpdateEntity(entity, model);
        await ctx.SaveChangesAsync(ct);

        if (!string.Equals(storedTimezone ?? "", entity.Timezone ?? "", StringComparison.Ordinal))
            await _changes.PublishWrittenAsync([typeof(PatientRecord)]);

        return PatientRecordMapper.ToDomainModel(entity);
    }
}
