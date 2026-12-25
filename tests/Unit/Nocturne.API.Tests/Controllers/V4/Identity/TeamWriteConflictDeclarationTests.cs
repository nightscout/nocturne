using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Services.Identity;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

/// <summary>
/// Every action whose write goes through the attempts of <see cref="TeamReasonWrites"/> declares the 409 of a
/// <see cref="TeamWriteContendedException"/>, so the generated client reads the code. Only a write that reads a
/// list of staff before its locks can run out: the access approval and edit, the staff rule, the staff reach,
/// the group deletion, additions and person removal, and the role edit. The others share the loop.
/// An action is found by its <see cref="TeamAccessService"/> parameter, and the role edit is named by hand, so
/// one that reaches such a write through a service its controller is constructed with is not seen.
/// </summary>
[Trait("Category", "Unit")]
public class TeamWriteConflictDeclarationTests
{
    private static IEnumerable<MethodInfo> TeamWrites => typeof(TeamsController).Assembly.GetTypes()
        .Where(t => typeof(ControllerBase).IsAssignableFrom(t))
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(TeamAccessService))
            && m.GetCustomAttributes<HttpMethodAttribute>().Any(a => !a.HttpMethods.Contains(HttpMethods.Get)))
        .Append(typeof(RoleController).GetMethod(nameof(RoleController.UpdateRole))!);

    public static TheoryData<string, string> Actions
    {
        get
        {
            var actions = new TheoryData<string, string>();
            foreach (var action in TeamWrites)
                actions.Add(action.DeclaringType!.Name, action.Name);
            return actions;
        }
    }

    [Theory]
    [MemberData(nameof(Actions))]
    public void A_team_write_declares_its_409(string controller, string action) =>
        TeamWrites.Single(m => m.DeclaringType!.Name == controller && m.Name == action)
            .GetCustomAttributes<ProducesResponseTypeAttribute>()
            .Should().Contain(a => a.StatusCode == StatusCodes.Status409Conflict && a.Type == typeof(ProblemDetails));

    [Fact]
    public void The_team_writes_of_both_controllers_are_seen() =>
        TeamWrites.Select(m => m.DeclaringType!.Name).Distinct()
            .Should().BeEquivalentTo(nameof(TeamsController), nameof(MemberInviteController), nameof(RoleController));
}
