using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Role = Nocturne.Core.Models.Authorization.Role;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// Seeding the default roles creates the roles that are missing and leaves every existing role as an admin set it.
/// </summary>
[Trait("Category", "Unit")]
public class RoleServiceTests
{
    [Fact]
    public async Task InitializeDefaultRoles_CreatesMissingRolesAndKeepsExistingSystemRolePermissions()
    {
        var edited = new Role
        {
            Id = Guid.CreateVersion7(),
            Name = "readable",
            Description = "Edited",
            Permissions = ["api:entries:read"],
            IsSystemRole = true,
        };
        var roles = new Mock<IRoleRepository>();
        roles.Setup(r => r.FindByNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string name, CancellationToken _) => name == "readable" ? edited : null);
        roles.Setup(r => r.CreateAsync(It.IsAny<NewRole>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((NewRole n, CancellationToken _) => new Role { Id = Guid.CreateVersion7(), Name = n.Name });
        var service = new RoleService(roles.Object, NullLogger<RoleService>.Instance);

        var created = await service.InitializeDefaultRolesAsync();

        created.Should().Be(8);
        roles.Verify(r => r.CreateAsync(It.Is<NewRole>(n => n.Name == "devicestatus-upload" && n.Permissions.SequenceEqual(new[] { "api:devicestatus:create" })), It.IsAny<CancellationToken>()), Times.Once);
        roles.Verify(r => r.CreateAsync(It.Is<NewRole>(n => n.Name == "activity" && n.Permissions.SequenceEqual(new[] { "api:activity:create" })), It.IsAny<CancellationToken>()), Times.Once);
        roles.Verify(r => r.CreateAsync(It.Is<NewRole>(n => n.Name == "aaps-client" && n.Permissions.SequenceEqual(new[] { "*:*:read", "api:settings:admin", "api:settings:create", "api:settings:update", "notifications:*:ack" })), It.IsAny<CancellationToken>()), Times.Once);
        roles.Verify(r => r.CreateAsync(It.Is<NewRole>(n => n.Name == "admin" && n.IsSystemRole), It.IsAny<CancellationToken>()), Times.Once);
        roles.Verify(r => r.CreateAsync(It.Is<NewRole>(n => n.Name == "readable"), It.IsAny<CancellationToken>()), Times.Never);
        roles.Verify(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteRole_KeepsABuiltInRoleAndItsAssignments(bool isSystemRole)
    {
        var role = new Role { Id = Guid.CreateVersion7(), Name = "readable", IsSystemRole = isSystemRole };
        var roles = new Mock<IRoleRepository>();
        roles.Setup(r => r.GetAsync(role.Id, It.IsAny<CancellationToken>())).ReturnsAsync(role);
        roles.Setup(r => r.DeleteAsync(role.Id, It.IsAny<CancellationToken>())).ReturnsAsync(0);
        var service = new RoleService(roles.Object, NullLogger<RoleService>.Instance);

        (await service.DeleteRoleAsync(role.Id)).Should().Be(!isSystemRole);

        roles.Verify(r => r.DeleteAsync(role.Id, It.IsAny<CancellationToken>()), isSystemRole ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_duplicate_name_is_quoted_to_one_short_line(bool onRename)
    {
        var name = new string('n', 30) + "\n" + new string('m', 470);
        var existing = new Role { Id = Guid.CreateVersion7(), Name = "old" };
        var roles = new Mock<IRoleRepository>();
        roles.Setup(x => x.FindByNameAsync(name, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Role { Id = Guid.CreateVersion7(), Name = name });
        roles.Setup(x => x.GetAsync(existing.Id, It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        var service = new RoleService(roles.Object, NullLogger<RoleService>.Instance);

        var refused = onRename
            ? await FluentActions.Awaiting(() => service.UpdateRoleAsync(new Role { Id = existing.Id, Name = name })).Should().ThrowAsync<InvalidOperationException>()
            : await FluentActions.Awaiting(() => service.CreateRoleAsync(new Role { Name = name })).Should().ThrowAsync<InvalidOperationException>();

        refused.Which.Message.Should().Be($"Role with name '{LogText.Quote(name)}' already exists");
        LogText.Quote(name).Should().HaveLength(LogText.MaxQuotedLength);
        refused.Which.Message.Should().NotContain("\n");
    }
}
