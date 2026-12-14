using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Tests.Mappers;

public class PatientInsulinMapperTests
{
    [Fact]
    public void TheOwnInsulinFlagSurvivesAWriteAndARead()
    {
        var entity = PatientInsulinMapper.ToEntity(new PatientInsulin { Name = "Fiasp (diluted U10)", IsOwnInsulin = true });

        entity.IsOwnInsulin.Should().BeTrue();
        PatientInsulinMapper.ToDomainModel(entity).IsOwnInsulin.Should().BeTrue();
    }

    [Fact]
    public void AnUpdateTakesTheOwnInsulinFlagFromTheModel()
    {
        var entity = new PatientInsulinEntity { IsOwnInsulin = false };

        PatientInsulinMapper.UpdateEntity(entity, new PatientInsulin { IsOwnInsulin = true });

        entity.IsOwnInsulin.Should().BeTrue();
    }

    [Fact]
    public void AnUpdateFromAModelWithoutTheFlagClearsIt()
    {
        var entity = new PatientInsulinEntity { IsOwnInsulin = true };

        PatientInsulinMapper.UpdateEntity(entity, new PatientInsulin { IsOwnInsulin = false });

        entity.IsOwnInsulin.Should().BeFalse();
    }

    [Fact]
    public void AnInsulinWithNoFlagIsNotOwn() =>
        PatientInsulinMapper.ToEntity(new PatientInsulin { Name = "Humalog" }).IsOwnInsulin.Should().BeFalse();
}
