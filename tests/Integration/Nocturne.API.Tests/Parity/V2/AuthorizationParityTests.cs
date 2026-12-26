using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Parity.V2;

/// <summary>Parity tests for /api/v2/authorization endpoints.</summary>
[Collection(ParityShards.Two)]
public class AuthorizationParityTests(ParityTestFixture fixture, ITestOutputHelper output) : ParityTestBase(fixture, output)
{
    [Fact]
    public Task RequestToken_Unknown_IsRefused() =>
        AssertGetParityAsync("/api/v2/authorization/request/wrong-0123456789abcdef");
}
