using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Devices;

namespace Nocturne.API.Tests.Controllers;

/// <summary>
/// The generated client throws on a declared 204 beside a 200 or 201 with a body, so an action
/// that may have nothing to return answers 200 with a type whose field is null instead. A 204
/// alone, as on a delete, stays allowed.
/// </summary>
public class NoContentBesideBodyGuardTests
{
    private static readonly int[] BodyStatuses = [StatusCodes.Status200OK, StatusCodes.Status201Created];

    private static (int Status, Type? Body) Declared(ProducesResponseTypeAttribute a) => (a.StatusCode, a.Type);

    private static bool HasTypedBody(Type? type) => type is not null && type != typeof(void);

    private static IEnumerable<string> Offenders(IEnumerable<Type> controllers) =>
        controllers
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(m => (Name: $"{t.Name}.{m.Name}", Declared: DeclaredResponses(m))))
            .Where(x => x.Declared.Any(d => d.Status == StatusCodes.Status204NoContent)
                && x.Declared.Any(d => BodyStatuses.Contains(d.Status) && HasTypedBody(d.Body)))
            .Select(x => x.Name);

    private static List<(int Status, Type? Body)> DeclaredResponses(MethodInfo method) =>
        method.GetCustomAttributes<ProducesResponseTypeAttribute>(inherit: true).Select(Declared).ToList();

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
        public void UntypedOkBeside204() { }
    }

    [Fact]
    public void TheGuardSeesA204BesideATypedBody()
    {
        Offenders([typeof(Fixture)]).Should().BeEquivalentTo(
            [nameof(Fixture) + "." + nameof(Fixture.TypedOkBeside204),
             nameof(Fixture) + "." + nameof(Fixture.GenericCreatedBeside204)]);
    }
}
