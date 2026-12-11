using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Devices;

namespace Nocturne.API.Tests.Controllers;

/// <summary>
/// The generated client throws on a declared 204 beside a 200 or 201 with a body, so an action
/// that may have nothing to return answers 200 with a type whose field is null instead. A 204
/// alone, as on a delete, stays allowed. A 200 or 201 declared without a type takes the action's
/// return type, as ASP.NET's API explorer does.
/// </summary>
[Trait("Category", "Guard")]
public class NoContentBesideBodyGuardTests
{
    private static readonly int[] BodyStatuses = [StatusCodes.Status200OK, StatusCodes.Status201Created];

    private static IEnumerable<string> Offenders(IEnumerable<Type> controllers) =>
        controllers
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => !m.IsSpecialName && m.DeclaringType != typeof(ControllerBase) && m.DeclaringType != typeof(object))
                .Where(m => HasNoContentBesideBody(t, m))
                .Select(m => $"{t.Name}.{m.Name}"));

    private static bool HasNoContentBesideBody(Type controller, MethodInfo method)
    {
        var declared = controller.GetCustomAttributes<ProducesResponseTypeAttribute>(inherit: true)
            .Concat(method.GetCustomAttributes<ProducesResponseTypeAttribute>(inherit: true))
            .ToList();

        return declared.Any(d => d.StatusCode == StatusCodes.Status204NoContent)
            && declared.Any(d => BodyStatuses.Contains(d.StatusCode) && HasBody(d.Type, method));
    }

    private static bool HasBody(Type declared, MethodInfo method) =>
        declared != typeof(void) || ReturnedBody(method.ReturnType) is not null;

    private static Type? ReturnedBody(Type returnType)
    {
        if (returnType.IsGenericType
            && (returnType.GetGenericTypeDefinition() == typeof(Task<>) || returnType.GetGenericTypeDefinition() == typeof(ValueTask<>)))
        {
            returnType = returnType.GetGenericArguments()[0];
        }

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ActionResult<>))
        {
            return returnType.GetGenericArguments()[0];
        }

        return returnType == typeof(void) || returnType == typeof(Task) || returnType == typeof(ValueTask)
            || typeof(IActionResult).IsAssignableFrom(returnType)
            ? null
            : returnType;
    }

    [Fact]
    public void NoActionDeclaresA204BesideATypedBody()
    {
        var controllers = typeof(TransmitterStatusController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract);

        Offenders(controllers).Should().BeEmpty();
    }

    private sealed class Fixture
    {
        [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public void TypedOkBeside204() { }

        [ProducesResponseType<string>(StatusCodes.Status201Created)]
        [ProducesResponseType<string>(StatusCodes.Status204NoContent)]
        public void GenericCreatedBeside204() { }

        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public void NoContentAlone() { }

        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public Task<ActionResult<string>> UntypedOkOnAnActionResultBeside204() => throw new NotSupportedException();

        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public void UntypedOkOnVoidBeside204() { }

        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public Task<IActionResult> UntypedOkOnAnActionBeside204() => throw new NotSupportedException();
    }

    private abstract class BaseFixture
    {
        [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public void InheritedTypedOkBeside204() { }
    }

    private sealed class ConcreteFixture : BaseFixture;

    [ProducesResponseType(StatusCodes.Status204NoContent)]
    private sealed class ControllerLevelFixture
    {
        [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
        public void TypedOk() { }
    }

    [Fact]
    public void TheGuardSeesA204BesideATypedBody()
    {
        Offenders([typeof(Fixture)]).Should().BeEquivalentTo(
            [nameof(Fixture) + "." + nameof(Fixture.TypedOkBeside204),
             nameof(Fixture) + "." + nameof(Fixture.GenericCreatedBeside204),
             nameof(Fixture) + "." + nameof(Fixture.UntypedOkOnAnActionResultBeside204)]);
    }

    [Fact]
    public void TheGuardSeesAnInheritedAction_NamedByTheConcreteController()
    {
        Offenders([typeof(ConcreteFixture)]).Should().BeEquivalentTo(
            [nameof(ConcreteFixture) + "." + nameof(BaseFixture.InheritedTypedOkBeside204)]);
    }

    [Fact]
    public void TheGuardSeesAControllerLevel204()
    {
        Offenders([typeof(ControllerLevelFixture)]).Should().BeEquivalentTo(
            [nameof(ControllerLevelFixture) + "." + nameof(ControllerLevelFixture.TypedOk)]);
    }
}
