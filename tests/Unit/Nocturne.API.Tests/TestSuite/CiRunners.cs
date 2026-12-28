using System.Security.Cryptography;
using System.Text;
using Nocturne.API.Tests.TestSuite;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit.Abstractions;

[assembly: TestFramework(
    "Nocturne.API.Tests.TestSuite." + nameof(ApiUnitTestFramework), "Nocturne.API.Tests")]

namespace Nocturne.API.Tests.TestSuite;

/// <summary>
/// The CI runners the unit suite is split across: the <c>api-&lt;runner&gt;</c> parts of the <c>unit</c>
/// matrix in <c>.github/workflows/tests.yml</c>.
/// </summary>
/// <remarks>
/// A hash of its collection's name places a class, so a new class needs no entry anywhere.
/// <see cref="SlowestClassesFirst.Slowest"/> places the few classes whose duration decides a runner's.
/// The hash is one that every process computes alike, which <see cref="string.GetHashCode()"/> is not: were
/// the runners to disagree on a class, it could run on none.
/// </remarks>
public static class CiRunners
{
    public static readonly IReadOnlyList<int> All = [1, 2];

    public static int Of(ITestCollection collection) =>
        SlowestClassesFirst.RunnerOf(collection)
        ?? All[SHA256.HashData(Encoding.UTF8.GetBytes(collection.DisplayName))[0] % All.Count];
}

/// <summary>Gives each test of this suite its runner.</summary>
public sealed class ApiUnitTestFramework(IMessageSink messageSink)
    : CiRunnerTestFramework(messageSink, CiRunners.Of);
