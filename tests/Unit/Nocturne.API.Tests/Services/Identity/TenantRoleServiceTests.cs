using Microsoft.EntityFrameworkCore.Diagnostics;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.Core.Models;
using Npgsql;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// In-memory provider tests: they exercise the service's own tenant predicates and the context
/// pin it sets, not the PostgreSQL Row Level Security policies, which have no equivalent here.
/// </summary>
public class TenantRoleServiceTests : IDisposable
{
    private readonly NocturneDbContext _context;
    private readonly TenantRoleService _service;
    private readonly Guid _tenantId = Guid.CreateVersion7();

    /// <summary>
    /// Hands out contexts over the same in-memory database, so the seed context
    /// <see cref="TenantRoleService.SeedRolesForTenantAsync"/> creates writes where the test's
    /// own context can read it.
    /// </summary>
    private sealed class SharedInMemoryFactory(string dbName) : IDbContextFactory<NocturneDbContext>
    {
        public List<NocturneDbContext> Handed { get; } = [];

        public IAuditContext? Actor { get; set; }

        public IInterceptor[] Interceptors { get; init; } = [];

        public NocturneDbContext CreateDbContext()
        {
            var context = TestDbContextFactory.CreateInMemoryContext(dbName, Interceptors).ActingAs(Actor);
            Handed.Add(context);
            return context;
        }
    }

    private readonly SharedInMemoryFactory _factory;
    private readonly string _dbName;

    private sealed class UniqueViolationOnSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw UniqueViolation();
    }

    public TenantRoleServiceTests()
    {
        var dbName = Guid.NewGuid().ToString();
        _dbName = dbName;
        var factory = new SharedInMemoryFactory(dbName);
        _factory = factory;
        _context = TestDbContextFactory.CreateInMemoryContext(dbName);
        _context.Tenants.Add(new TenantEntity
        {
            Id = _tenantId,
            Slug = "test",
            DisplayName = "Test Tenant",
        });
        _context.SaveChanges();
        _service = new TenantRoleService(new TenantMembershipRepository(factory.AsNocturneFactory(), AccountLinkRoutes.Off), TimeProvider.System, Moq.Mock.Of<Nocturne.Core.Contracts.Identity.IMemberInviteRepository>(), new Nocturne.Infrastructure.Data.Repositories.TeamRepository(factory.AsNocturneFactory()), factory.AsNocturneFactory(), new Nocturne.API.Services.Auth.GrantRevocationService(new Nocturne.API.Services.Auth.GuestSessionCacheService(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())), new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())));
    }

    [Fact]
    public async Task GetAssignableRolesAsync_ListsExactlyTheRolesValidateRoleGrantAsyncAccepts()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var granter = new[] { Scope.MembersInvite, Scope.MembersManage, "glucose.read" };

        var assignable = await _service.GetAssignableRolesAsync(_tenantId, granter);
        var all = await _service.GetRolesAsync(_tenantId, granter);

        foreach (var role in all)
        {
            var validation = await _service.ValidateRoleGrantAsync(_tenantId, [role.Id], granter);
            assignable.Any(r => r.Id == role.Id).Should().Be(validation.Ok, role.Slug);
            role.CanGrant.Should().Be(validation.Ok, role.Slug);
        }

        assignable.Should().NotBeEmpty();
        assignable.Should().NotContain(r => r.Slug == RoleSeeds.Owner);
        assignable.Count.Should().BeLessThan(all.Count);
    }

    [Fact]
    public async Task ValidateRoleGrantAsync_refuses_a_role_of_another_tenant_with_its_code_and_reason()
    {
        var validation = await _service.ValidateRoleGrantAsync(_tenantId, [Guid.CreateVersion7()], [Scope.FullAccess]);

        validation.Ok.Should().BeFalse();
        validation.Refusal.Should().Be(new RoleGrantRefusal(
            RoleGrantValidation.ForeignRole, "One or more role IDs do not belong to this tenant."));
    }

    [Fact]
    public async Task ValidateRoleGrantAsync_refuses_a_role_wider_than_the_granter_with_the_ceilings_reason()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var owner = (await _service.GetRolesAsync(_tenantId, [Scope.FullAccess])).Single(r => r.Slug == RoleSeeds.Owner);

        var validation = await _service.ValidateRoleGrantAsync(_tenantId, [owner.Id], [Scope.GlucoseRead]);

        validation.Refusal.Should().Be(new RoleGrantRefusal(
            RoleGrantValidation.ExceedsGranter, "Cannot grant '*' because the caller does not hold it."));
    }

    [Fact]
    public async Task GetRolesAsync_ListsARoleTheCallerCannotGrantAsNotGrantable()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var administrator = RoleSeeds.Permissions[RoleSeeds.Admin];

        var roles = await _service.GetRolesAsync(_tenantId, administrator);

        roles.Should().HaveCount(7);
        roles.Single(r => r.Slug == RoleSeeds.Owner).CanGrant.Should().BeFalse();
        roles.Single(r => r.Slug == RoleSeeds.Admin).CanGrant.Should().BeTrue();
    }

    [Fact]
    public async Task GetAssignableRolesAsync_ForSuperuser_ListsEveryRole()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);

        var assignable = await _service.GetAssignableRolesAsync(_tenantId, [Scope.FullAccess]);

        assignable.Should().HaveCount(7);
    }

    [Fact]
    public async Task SeedRolesForTenantAsync_CreatesAllSevenSeedRoles()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var roles = await _context.TenantRoles.Where(r => r.TenantId == _tenantId).ToListAsync();
        roles.Should().HaveCount(7);
        roles.Should().Contain(r => r.Slug == "owner" && r.IsSystem);
        roles.Should().Contain(r => r.Slug == "admin" && r.IsSystem);
        roles.Should().Contain(r => r.Slug == "caretaker" && r.IsSystem);
        roles.Should().Contain(r => r.Slug == "viewer" && r.IsSystem);
        roles.Should().Contain(r => r.Slug == "clinician" && r.IsSystem);
        roles.Should().Contain(r => r.Slug == "follower" && r.IsSystem);
        roles.Should().Contain(r => r.Slug == "denied" && r.IsSystem);
    }

    [Fact]
    public async Task SeedRolesForTenantAsync_SeedsOnAContextPinnedToTheTenant()
    {
        // On every tenant-creation entry point the request's own scope reads another tenant, or
        // none, so the seed writes through a context of its own pinned to the new one.
        await _service.SeedRolesForTenantAsync(_tenantId);

        _factory.Handed.Should().ContainSingle("the seed takes exactly one context of its own");
        _factory.Handed[0].TenantId.Should().Be(_tenantId);
        _context.ChangeTracker.Entries<TenantRoleEntity>().Should().BeEmpty(
            "the roles are written through that context, not the test's own");
    }

    [Fact]
    public async Task GetEffectivePermissionsAsync_ForAnUnreachableMember_ReturnsNoPermissions()
    {
        // A membership id the context cannot resolve is a refusal, not a fault.
        var effective = await _service.GetEffectivePermissionsAsync(Guid.CreateVersion7());

        effective.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateRoleAsync_CreatesCustomRole()
    {
        var result = (await _service.CreateRoleAsync(_tenantId, "School Nurse", "Read-only for school staff", ["glucose.read", "reports.read"], [Scope.FullAccess])).Role!;
        result.Name.Should().Be("School Nurse");
        result.Slug.Should().Be("school-nurse");
        result.Description.Should().Be("Read-only for school staff");
        result.Permissions.Should().BeEquivalentTo(["glucose.read", "reports.read"]);
        result.IsSystem.Should().BeFalse();
    }

    [Theory]
    [InlineData("Owner")]
    [InlineData("caretaker")]
    [InlineData("  VIEWER ")]
    [InlineData("Admin!")]
    public async Task CreateRoleAsync_NamedAfterASeedRole_IsRefusedAsReserved(string name)
    {
        await _service.SeedRolesForTenantAsync(_tenantId);

        var result = await _service.CreateRoleAsync(_tenantId, name, null, ["glucose.read"], [Scope.FullAccess]);

        result.Role.Should().BeNull();
        result.Refusal!.Code.Should().Be(SaveRoleResult.NameReserved);
        (await _context.TenantRoles.CountAsync(r => r.TenantId == _tenantId)).Should().Be(7);
    }

    [Fact]
    public async Task CreateRoleAsync_NamedAfterADeletedSeedRole_IsStillReserved()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var caretaker = await _context.TenantRoles.FirstAsync(r => r.TenantId == _tenantId && r.Slug == RoleSeeds.Caretaker);
        (await _service.DeleteRoleAsync(_tenantId, caretaker.Id, caller: null)).Ok.Should().BeTrue();

        var result = await _service.CreateRoleAsync(_tenantId, "Caretaker", null, ["glucose.read"], [Scope.FullAccess]);

        result.Refusal!.Code.Should().Be(SaveRoleResult.NameReserved);
    }

    [Theory]
    [InlineData("School Nurse")]
    [InlineData("school nurse")]
    [InlineData("SCHOOL   NURSE")]
    [InlineData("school-nurse")]
    public async Task CreateRoleAsync_WhoseSlugAnotherCustomRoleHolds_IsRefusedAsTaken(string name)
    {
        await _service.CreateRoleAsync(_tenantId, "School Nurse", null, ["glucose.read"], [Scope.FullAccess]);

        var result = await _service.CreateRoleAsync(_tenantId, name, null, ["glucose.read"], [Scope.FullAccess]);

        result.Role.Should().BeNull();
        result.Refusal!.Code.Should().Be(SaveRoleResult.NameTaken);
        (await _context.TenantRoles.CountAsync(r => r.TenantId == _tenantId && r.Slug == "school-nurse")).Should().Be(1);
    }

    [Fact]
    public async Task CreateRoleAsync_WhoseSlugAnotherTenantHolds_Succeeds()
    {
        var otherTenantId = Guid.CreateVersion7();
        _context.Tenants.Add(new TenantEntity { Id = otherTenantId, Slug = "other", DisplayName = "Other Tenant" });
        _context.TenantRoles.Add(new TenantRoleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = otherTenantId,
            Name = "Night Shift",
            Slug = "night-shift",
            Permissions = [Scope.GlucoseRead],
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await _service.CreateRoleAsync(_tenantId, "Night Shift", null, ["glucose.read"], [Scope.FullAccess]);

        result.Role.Should().NotBeNull();
    }

    [Fact]
    public async Task CreateRoleAsync_LosingARaceOnTheSlugIndex_IsRefusedAsTaken()
    {
        var repository = new Mock<TenantMembershipRepository>(_factory.AsNocturneFactory(), AccountLinkRoutes.Off) { CallBase = true };
        repository
            .Setup(r => r.CreateRoleAsync(It.IsAny<NewTenantRole>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(UniqueViolation());
        var service = new TenantRoleService(repository.Object, TimeProvider.System, Moq.Mock.Of<Nocturne.Core.Contracts.Identity.IMemberInviteRepository>(), Moq.Mock.Of<Nocturne.Core.Contracts.Identity.ITeamRepository>(), Moq.Mock.Of<Nocturne.Infrastructure.Data.Services.INocturneDbContextFactory>(), new Nocturne.API.Services.Auth.GrantRevocationService(new Nocturne.API.Services.Auth.GuestSessionCacheService(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())), new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())));

        var result = await service.CreateRoleAsync(_tenantId, "Night Shift", null, ["glucose.read"], [Scope.FullAccess]);

        result.Role.Should().BeNull();
        result.Refusal!.Code.Should().Be(SaveRoleResult.NameTaken);
    }

    [Fact]
    public async Task CreateRoleAsync_FailingOnSomethingOtherThanTheSlugIndex_Throws()
    {
        var repository = new Mock<TenantMembershipRepository>(_factory.AsNocturneFactory(), AccountLinkRoutes.Off) { CallBase = true };
        repository
            .Setup(r => r.CreateRoleAsync(It.IsAny<NewTenantRole>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException(
                "foreign key",
                new PostgresException("foreign key", "ERROR", "ERROR", PostgresErrorCodes.ForeignKeyViolation)));
        var service = new TenantRoleService(repository.Object, TimeProvider.System, Moq.Mock.Of<Nocturne.Core.Contracts.Identity.IMemberInviteRepository>(), Moq.Mock.Of<Nocturne.Core.Contracts.Identity.ITeamRepository>(), Moq.Mock.Of<Nocturne.Infrastructure.Data.Services.INocturneDbContextFactory>(), new Nocturne.API.Services.Auth.GrantRevocationService(new Nocturne.API.Services.Auth.GuestSessionCacheService(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())), new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())));

        var act = () => service.CreateRoleAsync(_tenantId, "Night Shift", null, ["glucose.read"], [Scope.FullAccess]);

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task UpdateRoleAsync_ChangingThePermissions_AuditsTheGainedAndLostAgainstTheCaller()
    {
        var caller = Guid.CreateVersion7();
        _factory.Actor = new TestAuditActor { SubjectId = caller };
        var role = (await _service.CreateRoleAsync(_tenantId, "Night Shift", null, ["glucose.read", "reports.read"], [Scope.FullAccess])).Role!;

        await _service.UpdateRoleAsync(
            _tenantId, role.Id, "Night Shift", null, ["reports.read", "devices.read"], ReadOf(role), [Scope.FullAccess], null, allows: null);

        var row = await _context.AuthAuditLog.AsNoTracking().SingleAsync();
        row.EventType.Should().Be(AuthAuditEventType.RolePermissionsChanged);
        row.ActorSubjectId.Should().Be(caller);
        row.TenantId.Should().Be(_tenantId);
        row.DetailsJson.Should().Be(
            $$"""{"role_id":"{{role.Id}}","role":"night-shift","gained":["devices.read"],"lost":["glucose.read"],"kind":"tenant"}""");
    }

    /// <summary>The role changed after the edit was judged: only the editor's own change is written.</summary>
    [Fact]
    public async Task UpdateRoleAsync_OfARoleChangedAfterItWasRead_AppliesOnlyTheEditorsChange()
    {
        var role = (await _service.CreateRoleAsync(
            _tenantId, "Night Shift", null, ["glucose.read", "audit.manage", "treatments.read"], [Scope.FullAccess])).Role!;
        await _service.UpdateRoleAsync(
            _tenantId, role.Id, "Night Shift", null, ["glucose.read", "treatments.read", "reports.read"], ReadOf(role), [Scope.FullAccess], null, allows: null);

        var result = await _service.UpdateRoleAsync(
            _tenantId, role.Id, "Night Shift", null, ["glucose.read", "audit.manage", "devices.read"], ReadOf(role), [Scope.FullAccess], null, allows: null);

        result!.Role!.Permissions.Should().BeEquivalentTo(
            ["glucose.read", "reports.read", "devices.read"],
            "the removal of audit.manage and the addition of reports.read were made after the read");
    }

    private static TenantRoleRead ReadOf(TenantRoleDto role) => new(role.Name, role.Description, role.Permissions);

    private static TenantRoleRead ReadOf(TenantRoleEntity role) => new(role.Name, role.Description, role.Permissions);

    [Theory]
    [InlineData("Night Shift", "nights", "Late Shift", "late-shift", "changed elsewhere")]
    [InlineData("Early Shift", "nights", "Early Shift", "early-shift", "changed elsewhere")]
    [InlineData("Night Shift", null, "Late Shift", "late-shift", null)]
    public async Task UpdateRoleAsync_OfARoleRenamedAfterItWasRead_ChangesOnlyTheNameOrDescriptionTheEditorChanged(
        string name, string? description, string expectedName, string expectedSlug, string? expectedDescription)
    {
        var role = (await _service.CreateRoleAsync(
            _tenantId, "Night Shift", "nights", ["glucose.read"], [Scope.FullAccess])).Role!;
        await _service.UpdateRoleAsync(
            _tenantId, role.Id, "Late Shift", "changed elsewhere", ["glucose.read"], ReadOf(role), [Scope.FullAccess], null, allows: null);

        var result = await _service.UpdateRoleAsync(
            _tenantId, role.Id, name, description, ["glucose.read", "devices.read"], ReadOf(role), [Scope.FullAccess], null, allows: null);

        result!.Role.Should().BeEquivalentTo(new
        {
            Name = expectedName,
            Slug = expectedSlug,
            Description = expectedDescription,
            Permissions = new[] { "glucose.read", "devices.read" },
        });
    }

    [Fact]
    public async Task UpdateRoleAsync_FromAnOldPage_IsNotRefusedForANameTheEditorLeftThatAnotherRoleNowHas()
    {
        var role = (await _service.CreateRoleAsync(_tenantId, "Night Shift", null, ["glucose.read"], [Scope.FullAccess])).Role!;
        await _service.UpdateRoleAsync(
            _tenantId, role.Id, "Late Shift", null, ["glucose.read"], ReadOf(role), [Scope.FullAccess], null, allows: null);
        await _service.CreateRoleAsync(_tenantId, "Night Shift", null, ["glucose.read"], [Scope.FullAccess]);

        var result = await _service.UpdateRoleAsync(
            _tenantId, role.Id, "Night Shift", null, ["devices.read"], ReadOf(role), [Scope.FullAccess], null, allows: null);

        result!.Role!.Name.Should().Be("Late Shift");
        result.Role.Permissions.Should().Equal("devices.read");
    }

    [Fact]
    public async Task UpdateRoleAsync_RenamingWithTheSamePermissions_AuditsNothing()
    {
        var role = (await _service.CreateRoleAsync(_tenantId, "Night Shift", null, ["glucose.read", "reports.read"], [Scope.FullAccess])).Role!;

        await _service.UpdateRoleAsync(
            _tenantId, role.Id, "Late Shift", "described", ["reports.read", "glucose.read"], ReadOf(role), [Scope.FullAccess], null, allows: null);

        (await _context.AuthAuditLog.AsNoTracking().ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateRoleAsync_RenamedToAnotherCustomRolesSlug_IsRefusedAsTaken()
    {
        var first = (await _service.CreateRoleAsync(_tenantId, "Night Shift", null, ["glucose.read"], [Scope.FullAccess])).Role!;
        await _service.CreateRoleAsync(_tenantId, "Day Shift", null, ["glucose.read"], [Scope.FullAccess]);

        var result = await _service.UpdateRoleAsync(
            _tenantId, first.Id, "day  SHIFT", "changed", ["reports.read"], ReadOf(first), [Scope.FullAccess], null, allows: null);

        result!.Role.Should().BeNull();
        result.Refusal!.Code.Should().Be(SaveRoleResult.NameTaken);
        var untouched = await _context.TenantRoles.AsNoTracking().FirstAsync(r => r.Id == first.Id);
        untouched.Name.Should().Be("Night Shift");
        untouched.Slug.Should().Be("night-shift");
        untouched.Permissions.Should().BeEquivalentTo(["glucose.read"]);
    }

    [Fact]
    public async Task UpdateRoleAsync_OfTheOwnerRole_ThrowsTheRefusal()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var owner = (await _service.GetRolesAsync(_tenantId, [Scope.FullAccess])).Single(r => r.Slug == RoleSeeds.Owner);

        var update = () => _service.UpdateRoleAsync(
            _tenantId, owner.Id, "Owner", null, ["glucose.read"], ReadOf(owner), [Scope.FullAccess], null, allows: null);

        (await update.Should().ThrowAsync<InputRefusedException>()).Which.Message.Should().Be("Cannot modify the owner role.");
    }

    [Fact]
    public async Task UpdateRoleAsync_RenamedToASeedRolesSlug_IsRefusedAsReserved()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var custom = (await _service.CreateRoleAsync(_tenantId, "Night Shift", null, ["glucose.read"], [Scope.FullAccess])).Role!;

        var result = await _service.UpdateRoleAsync(
            _tenantId, custom.Id, "Owner", null, ["glucose.read"], ReadOf(custom), [Scope.FullAccess], null, allows: null);

        result!.Refusal!.Code.Should().Be(SaveRoleResult.NameReserved);
    }

    [Fact]
    public async Task UpdateRoleAsync_RenamedToItsOwnSlug_Succeeds()
    {
        var custom = (await _service.CreateRoleAsync(_tenantId, "Night Shift", null, ["glucose.read"], [Scope.FullAccess])).Role!;

        var result = await _service.UpdateRoleAsync(
            _tenantId, custom.Id, "NIGHT shift", null, ["glucose.read"], ReadOf(custom), [Scope.FullAccess], null, allows: null);

        result!.Role!.Name.Should().Be("NIGHT shift");
        result.Role.Slug.Should().Be("night-shift");
    }

    [Fact]
    public async Task UpdateRoleAsync_OfASeedRoleKeepingItsName_Succeeds()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var viewer = await _context.TenantRoles.FirstAsync(r => r.TenantId == _tenantId && r.Slug == RoleSeeds.Viewer);

        var result = await _service.UpdateRoleAsync(
            _tenantId, viewer.Id, "Viewer", "edited", ["glucose.read"], ReadOf(viewer), [Scope.FullAccess], null, allows: null);

        result!.Role!.Description.Should().Be("edited");
    }

    [Fact]
    public async Task UpdateRoleAsync_OfASeedRoleRenamedAwayAndBack_KeepsItsSlugAndSucceeds()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var viewer = await _context.TenantRoles.FirstAsync(r => r.TenantId == _tenantId && r.Slug == RoleSeeds.Viewer);

        var away = await _service.UpdateRoleAsync(
            _tenantId, viewer.Id, "Readers", null, ["glucose.read"], ReadOf(viewer), [Scope.FullAccess], null, allows: null);
        var back = await _service.UpdateRoleAsync(
            _tenantId, viewer.Id, "Viewer", null, ["glucose.read"], ReadOf(away!.Role!), [Scope.FullAccess], null, allows: null);

        away.Role!.Slug.Should().Be(RoleSeeds.Viewer);
        back!.Role!.Name.Should().Be("Viewer");
        back.Role.Slug.Should().Be(RoleSeeds.Viewer);
    }

    [Fact]
    public async Task UpdateRoleAsync_LosingARaceOnTheSlugIndex_IsRefusedAsTaken()
    {
        var custom = (await _service.CreateRoleAsync(_tenantId, "Night Shift", null, ["glucose.read"], [Scope.FullAccess])).Role!;
        var racing = new SharedInMemoryFactory(_dbName) { Interceptors = [new UniqueViolationOnSave()] }.AsNocturneFactory();
        var service = new TenantRoleService(
            new TenantMembershipRepository(racing, AccountLinkRoutes.Off), TimeProvider.System,
            Moq.Mock.Of<Nocturne.Core.Contracts.Identity.IMemberInviteRepository>(), new Nocturne.Infrastructure.Data.Repositories.TeamRepository(racing),
            racing, new Nocturne.API.Services.Auth.GrantRevocationService(new Nocturne.API.Services.Auth.GuestSessionCacheService(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())), new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())));

        var result = await service.UpdateRoleAsync(
            _tenantId, custom.Id, "Day Shift", null, ["glucose.read"], ReadOf(custom), [Scope.FullAccess], null, allows: null);

        result!.Refusal!.Code.Should().Be(SaveRoleResult.NameTaken);
    }

    private static DbUpdateException UniqueViolation() =>
        new("duplicate key", new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation));

    [Fact]
    public async Task DeleteRoleAsync_BlocksOwnerDeletion()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var ownerRole = await _context.TenantRoles.FirstAsync(r => r.Slug == "owner" && r.TenantId == _tenantId);
        var result = await _service.DeleteRoleAsync(_tenantId, ownerRole.Id, caller: null);
        result.Ok.Should().BeFalse();
        result.Refusal!.Code.Should().Be("owner_role_protected");
    }

    [Fact]
    public async Task DeleteRoleAsync_RemovesRoleFromMembers()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var followerRole = await _context.TenantRoles.FirstAsync(r => r.Slug == "viewer" && r.TenantId == _tenantId);
        var caretakerRole = await _context.TenantRoles.FirstAsync(r => r.Slug == "caretaker" && r.TenantId == _tenantId);

        var subject = new SubjectEntity { Id = Guid.CreateVersion7(), Name = "Member" };
        _context.Subjects.Add(subject);
        var member = new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId, SubjectId = subject.Id };
        _context.TenantMembers.Add(member);
        _context.TenantMemberRoles.AddRange(
            new TenantMemberRoleEntity { Id = Guid.CreateVersion7(), TenantMemberId = member.Id, TenantRoleId = followerRole.Id },
            new TenantMemberRoleEntity { Id = Guid.CreateVersion7(), TenantMemberId = member.Id, TenantRoleId = caretakerRole.Id }
        );
        await _context.SaveChangesAsync();

        var result = await _service.DeleteRoleAsync(_tenantId, followerRole.Id, caller: null);
        result.Ok.Should().BeTrue();

        var remainingRoles = await _context.TenantMemberRoles.Where(mr => mr.TenantMemberId == member.Id).ToListAsync();
        remainingRoles.Should().HaveCount(1);
        remainingRoles[0].TenantRoleId.Should().Be(caretakerRole.Id);
    }

    [Fact]
    public async Task DeleteRoleAsync_BlocksIfMemberWouldHaveZeroPermissions()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var followerRole = await _context.TenantRoles.FirstAsync(r => r.Slug == "viewer" && r.TenantId == _tenantId);

        var subject = new SubjectEntity { Id = Guid.CreateVersion7(), Name = "Member" };
        _context.Subjects.Add(subject);
        var member = new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = _tenantId, SubjectId = subject.Id };
        _context.TenantMembers.Add(member);
        _context.TenantMemberRoles.Add(new TenantMemberRoleEntity { Id = Guid.CreateVersion7(), TenantMemberId = member.Id, TenantRoleId = followerRole.Id });
        await _context.SaveChangesAsync();

        var result = await _service.DeleteRoleAsync(_tenantId, followerRole.Id, caller: null);
        result.Ok.Should().BeFalse();
        result.Refusal!.Code.Should().Be("members_would_lose_all_permissions");
    }

    [Fact]
    public async Task GetEffectivePermissionsAsync_UnionsRolesAndDirectPermissions()
    {
        await _service.SeedRolesForTenantAsync(_tenantId);
        var followerRole = await _context.TenantRoles.FirstAsync(r => r.Slug == "viewer" && r.TenantId == _tenantId);

        var subject = new SubjectEntity { Id = Guid.CreateVersion7(), Name = "Member" };
        _context.Subjects.Add(subject);
        var member = new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenantId,
            SubjectId = subject.Id,
            DirectPermissions = ["treatments.read"],
        };
        _context.TenantMembers.Add(member);
        _context.TenantMemberRoles.Add(new TenantMemberRoleEntity { Id = Guid.CreateVersion7(), TenantMemberId = member.Id, TenantRoleId = followerRole.Id });
        await _context.SaveChangesAsync();

        var effective = await _service.GetEffectivePermissionsAsync(member.Id);
        effective.Should().BeEquivalentTo(
            ["glucose.read", "reports.read", "device.notify", "device.actuate", "treatments.read"]);
    }

    [Fact]
    public async Task UpdateRoleAsync_ReturnsNull_ForAnotherTenantsRole()
    {
        var otherRoleId = await SeedOtherTenantViewerRoleAsync();

        var result = await _service.UpdateRoleAsync(
            _tenantId, otherRoleId, "Pwned", null, [Scope.FullAccess], new TenantRoleRead("Viewer", null, [Scope.GlucoseRead]), [Scope.FullAccess], null, allows: null);

        result.Should().BeNull("a role ID from another tenant must not resolve");

        var untouched = await _context.TenantRoles.AsNoTracking().FirstAsync(r => r.Id == otherRoleId);
        untouched.Name.Should().Be("Viewer");
        untouched.Permissions.Should().BeEquivalentTo([Scope.GlucoseRead]);
    }

    [Fact]
    public async Task DeleteRoleAsync_ReportsNotFound_ForAnotherTenantsRole()
    {
        var otherRoleId = await SeedOtherTenantViewerRoleAsync();

        var result = await _service.DeleteRoleAsync(_tenantId, otherRoleId, caller: null);

        result.Ok.Should().BeFalse();
        result.Refusal!.Code.Should().Be("role_not_found");
        (await _context.TenantRoles.AsNoTracking().AnyAsync(r => r.Id == otherRoleId)).Should().BeTrue();
    }

    [Fact]
    public async Task GetRoleByIdAsync_ReturnsNull_ForAnotherTenantsRole()
    {
        var otherRoleId = await SeedOtherTenantViewerRoleAsync();

        (await _service.GetRoleByIdAsync(_tenantId, otherRoleId, [Scope.FullAccess])).Should().BeNull();
    }

    private async Task<Guid> SeedOtherTenantViewerRoleAsync()
    {
        var otherTenantId = Guid.CreateVersion7();
        _context.Tenants.Add(new TenantEntity
        {
            Id = otherTenantId,
            Slug = "other",
            DisplayName = "Other Tenant",
        });

        var role = new TenantRoleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = otherTenantId,
            Name = "Viewer",
            Slug = "viewer",
            Permissions = [Scope.GlucoseRead],
            IsSystem = true,
        };
        _context.TenantRoles.Add(role);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        return role.Id;
    }

    public void Dispose() => _context.Dispose();
}
