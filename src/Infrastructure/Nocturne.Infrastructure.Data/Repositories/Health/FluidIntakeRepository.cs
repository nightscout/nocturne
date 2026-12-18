using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.Health;

public sealed class FluidIntakeRepository
    : ObservedHealthSeriesRepository<FluidIntake, FluidIntakeEntity>
{
    public FluidIntakeRepository(
        INocturneDbContextFactory contexts, TimeProvider time, IRecordChangePublisher? changes = null)
        : base(contexts, time, changes)
    {
    }

    internal FluidIntakeRepository(DbUnitOfWork unit, TimeProvider time)
        : base(unit, time)
    {
    }

    protected override DbSet<FluidIntakeEntity> Set(NocturneDbContext db) => db.FluidIntakes;

    protected override FluidIntake ToDomain(FluidIntakeEntity entity) => FluidIntakeMapper.ToDomainModel(entity);

    protected override FluidIntakeEntity ToEntity(FluidIntake model) => FluidIntakeMapper.ToEntity(model);

    protected override void Apply(FluidIntakeEntity entity, FluidIntake model) => FluidIntakeMapper.UpdateEntity(entity, model);
}
