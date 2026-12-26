using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Core.Contracts.Health;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.Health;

public sealed class StepCountRepository
    : ObservedHealthSeriesRepository<StepCount, StepCountEntity>
{
    public StepCountRepository(
        INocturneDbContextFactory contexts, TimeProvider time, IRecordChangePublisher? changes = null)
        : base(contexts, time, changes)
    {
    }

    internal StepCountRepository(DbUnitOfWork unit, TimeProvider time)
        : base(unit, time)
    {
    }

    protected override DbSet<StepCountEntity> Set(NocturneDbContext db) => db.StepCounts;

    protected override StepCount ToDomain(StepCountEntity entity) => StepCountMapper.ToDomainModel(entity);

    protected override StepCountEntity ToEntity(StepCount model) => StepCountMapper.ToEntity(model);

    protected override void Apply(StepCountEntity entity, StepCount model) => StepCountMapper.UpdateEntity(entity, model);

    protected override IQueryable<StepCountEntity> WithoutHidden(IQueryable<StepCountEntity> query, HiddenSourceSpans hidden) =>
        query.ExceptHidden(hidden);

    protected override StepCount ForUpdate(StepCountEntity stored, StepCount record)
    {
        record.Type ??= stored.Type;
        return record;
    }
}
