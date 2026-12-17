using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// "Who is Nocturne for" is stored once on the tenant row: unset until answered, overwritten by a
/// later answer, and never visible on another tenant.
/// </summary>
[Trait("Category", "Unit")]
public sealed class TenantServicePatientRelationshipTests : IDisposable
{
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _otherTenantId = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public TenantServicePatientRelationshipTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenantId, "mine");
        _db.SeedTenant(_otherTenantId, "theirs");
    }

    public void Dispose() => _db.Dispose();

    private TenantService Service() => new(
        _db.ContextFactory.AsNocturneFactory(),
        new TenantRepository(_db.ContextFactory.AsNocturneFactory()),
        new TenantMembershipRepository(_db.ContextFactory.AsNocturneFactory(), AccountLinkRoutes.Off),
        new SubjectRepository(_db.ContextFactory.AsNocturneFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
        new MemoryCache(new MemoryCacheOptions()),
        Options.Create(new OperatorConfiguration()),
        Mock.Of<IHttpClientFactory>(),
        Mock.Of<ITenantRoleService>(),
        new GrantRevocationService(
            new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())),
        TimeProvider.System,
        Mock.Of<ILogger<TenantService>>(), AccountLinkRoutes.Off, InertTeamStaff.Announcer(), new ConfiguredOidcProviderIds());

    [Fact]
    public async Task IsUnsetUntilAnswered()
    {
        (await Service().GetPatientRelationshipAsync(_tenantId)).Should().BeNull();
    }

    [Theory]
    [InlineData(PatientRelationship.Self)]
    [InlineData(PatientRelationship.Caregiver)]
    [InlineData(PatientRelationship.Helper)]
    public async Task StoresEachAnswer(PatientRelationship answer)
    {
        await Service().SetPatientRelationshipAsync(_tenantId, answer, null);

        (await Service().GetPatientRelationshipAsync(_tenantId)).Should().Be(answer);
    }

    [Fact]
    public async Task ALaterAnswerOverwritesTheFirst()
    {
        await Service().SetPatientRelationshipAsync(_tenantId, PatientRelationship.Helper, null);
        await Service().SetPatientRelationshipAsync(_tenantId, PatientRelationship.Self, null);

        (await Service().GetPatientRelationshipAsync(_tenantId)).Should().Be(PatientRelationship.Self);
    }

    [Fact]
    public async Task LeavesOtherTenantsUnanswered()
    {
        await Service().SetPatientRelationshipAsync(_tenantId, PatientRelationship.Caregiver, null);

        (await Service().GetPatientRelationshipAsync(_otherTenantId)).Should().BeNull();
    }

    /// <summary>
    /// Adds a person member in a save of its own, so it joins after every earlier one, and returns
    /// their subject id. The first to join is the helper.
    /// </summary>
    private Guid AddMember()
    {
        using var db = _db.CreateContext();
        var subject = new SubjectEntity { Id = Guid.CreateVersion7(), Name = "Person" };
        db.Subjects.Add(subject);
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(), TenantId = _tenantId, SubjectId = subject.Id,
        });
        db.SaveChanges();
        return subject.Id;
    }

    private DateTime? HandedOverAt()
    {
        using var db = _db.CreateContext();
        return db.Tenants.Single(t => t.Id == _tenantId).HandedOverAt;
    }

    [Theory]
    [InlineData(PatientRelationship.Self)]
    [InlineData(PatientRelationship.Caregiver)]
    public async Task TheRecipientReplacingTheHelpersAnswer_MarksTheTenantHandedOver(PatientRelationship answer)
    {
        var helper = AddMember();
        var recipient = AddMember();
        await Service().SetPatientRelationshipAsync(_tenantId, PatientRelationship.Helper, helper);

        await Service().SetPatientRelationshipAsync(_tenantId, answer, recipient);

        HandedOverAt().Should().NotBeNull();
        (await Service().GetPatientRelationshipAsync(_tenantId)).Should().Be(answer);
    }

    [Fact]
    public async Task TheHelperChangingTheirOwnAnswer_IsNotAHandover()
    {
        var helper = AddMember();
        AddMember();
        await Service().SetPatientRelationshipAsync(_tenantId, PatientRelationship.Helper, helper);

        await Service().SetPatientRelationshipAsync(_tenantId, PatientRelationship.Self, helper);

        HandedOverAt().Should().BeNull();
    }

    [Fact]
    public async Task AnAnswerWithNoCaller_IsNotAHandover()
    {
        var helper = AddMember();
        AddMember();
        await Service().SetPatientRelationshipAsync(_tenantId, PatientRelationship.Helper, helper);

        await Service().SetPatientRelationshipAsync(_tenantId, PatientRelationship.Self, null);

        HandedOverAt().Should().BeNull();
    }

    [Fact]
    public async Task AnAnswerOverAnythingButHelper_IsNotAHandover()
    {
        var owner = AddMember();
        var other = AddMember();
        await Service().SetPatientRelationshipAsync(_tenantId, PatientRelationship.Caregiver, owner);

        await Service().SetPatientRelationshipAsync(_tenantId, PatientRelationship.Self, other);

        HandedOverAt().Should().BeNull();
    }

    [Fact]
    public async Task DefaultGlucoseUnits_AreUnsetUntilChosenAndStayOnTheirTenant()
    {
        (await Service().GetDefaultGlucoseUnitsAsync(_tenantId)).Should().BeNull();

        await Service().SetDefaultGlucoseUnitsAsync(_tenantId, "mmol");

        (await Service().GetDefaultGlucoseUnitsAsync(_tenantId)).Should().Be("mmol");
        (await Service().GetDefaultGlucoseUnitsAsync(_otherTenantId)).Should().BeNull();
    }
}
