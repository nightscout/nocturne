using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

[Trait("Category", "Unit")]
public class ProfileMoveStamperTests
{
    private static readonly DateTime Night = new(2026, 6, 1, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Day = Night.AddHours(1);
    private static readonly DateTime Exercise = Night.AddHours(2);
    private static readonly DateTime Moved = Night.AddHours(1.5);

    private readonly Mock<ITherapySettingsRepository> _repo = new();
    private readonly ListLogger<ProfileMoveStamper> _logger = new();
    private readonly TherapySettings _night = new() { Id = Guid.NewGuid(), ProfileName = "Night", Timestamp = Night };
    private readonly Guid _day = Guid.NewGuid();

    public ProfileMoveStamperTests()
    {
        _repo.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ProfileStoreRow(_night.Id.ToString(), false, "Night", Night, false),
            new ProfileStoreRow(_day.ToString(), false, "Day", Day, false),
            new ProfileStoreRow(Guid.NewGuid().ToString(), false, "Exercise", Exercise, false),
        ]);
    }

    private ProfileMoveStamper Stamper()
    {
        var services = new ServiceCollection();
        services.AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor());
        services.AddScoped(_ => Mock.Of<ICategoryReadContext>());
        services.AddScoped(_ => _repo.Object);

        var request = services.BuildServiceProvider().CreateScope().ServiceProvider;
        request.GetRequiredService<ITenantAccessor>()
            .SetTenant(new TenantContext(Guid.CreateVersion7(), "t", "T", true, false));
        return new ProfileMoveStamper(request, _logger);
    }

    private static TherapySettings Written(DateTime at) => new() { ProfileName = "Night", Timestamp = at };

    [Fact]
    public async Task AMove_StampsTheRowsThatJoinedTheRowAtItsOldTime()
    {
        var stamper = Stamper();

        var move = await stamper.BeforeWriteAsync(_night, Moved, CancellationToken.None);
        await stamper.AfterWriteAsync(move, Written(Moved), CancellationToken.None);

        move.Dependents.Should().Contain(_day).And.NotContain(_night.Id);
        _repo.Verify(r => r.RaiseModifiedAtAsync(
            It.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(move.Dependents)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AWriteKeepingTheTimestamp_ReadsAndStampsNothing()
    {
        var stamper = Stamper();

        var move = await stamper.BeforeWriteAsync(_night, Night, CancellationToken.None);
        await stamper.AfterWriteAsync(move, Written(Night), CancellationToken.None);

        move.Dependents.Should().BeEmpty();
        _repo.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AWrittenRowThatKeptTheStoredTime_StampsNothing_ThoughDependentsWereRead()
    {
        var stamper = Stamper();
        var move = await stamper.BeforeWriteAsync(_night, Moved, CancellationToken.None);

        await stamper.AfterWriteAsync(move, Written(Night), CancellationToken.None);

        move.Dependents.Should().NotBeEmpty();
        _repo.Verify(r => r.RaiseModifiedAtAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AMoveWithNoDependents_StampsNothing()
    {
        await Stamper().AfterWriteAsync(new ProfileMove(Night, []), Written(Moved), CancellationToken.None);

        _repo.Verify(r => r.RaiseModifiedAtAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AStoreFailureReadingTheDependents_IsLogged_AndLeavesNoneToStamp()
    {
        _repo.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new DbUpdateException("down"));

        var move = await Stamper().BeforeWriteAsync(_night, Moved, CancellationToken.None);

        move.Dependents.Should().BeEmpty();
        _logger.Warnings.Should().ContainSingle()
            .Which.Should().Be("Could not read the rows that depend on a moved therapy settings row");
    }

    [Fact]
    public async Task AStoreFailureStampingTheDependents_IsLogged_AndDoesNotFailTheWrite()
    {
        _repo.Setup(r => r.RaiseModifiedAtAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException("down"));
        var stamper = Stamper();

        await stamper.AfterWriteAsync(new ProfileMove(Night, [_day]), Written(Moved), CancellationToken.None);

        _logger.Warnings.Should().ContainSingle()
            .Which.Should().Be("Could not stamp the rows that depended on a moved therapy settings row");
    }

    [Fact]
    public void TheDomainServices_RegisterTheStamperPerScope()
    {
        new ServiceCollection().AddDomainServices()
            .Should().ContainSingle(d => d.ServiceType == typeof(IProfileMoveStamper))
            .Which.Should().Match<ServiceDescriptor>(d =>
                d.ImplementationType == typeof(ProfileMoveStamper) && d.Lifetime == ServiceLifetime.Scoped);
    }
}
