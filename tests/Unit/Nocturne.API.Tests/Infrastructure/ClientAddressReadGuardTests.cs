using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The connection's address is the SvelteKit container's for a request it made for a browser, so a
/// recorder that reads it names the wrong client. Everything in the API takes the client's address
/// from <c>HttpContext.GetClientAddress()</c>, which <c>ClientAddressResolver</c> settles.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ClientAddressReadGuardTests
{
    /// <summary>The two members that read the connection: the resolver and the accessor, where no resolver is registered.</summary>
    private static readonly string[] Readers =
    [
        "src/API/Nocturne.API/Authorization/ClientAddressResolver.cs: ClientAddressResolver.Resolve",
        "src/API/Nocturne.API/Extensions/HttpContextExtensions.cs: HttpContextExtensions.GetClientIpAddress",
    ];

    private const string Address = nameof(ConnectionInfo.RemoteIpAddress);

    private static readonly AllowlistFence Reads = new(
        "a recorder reading Connection.RemoteIpAddress records the web container, not the client",
        Readers,
        AllowlistFence.Using(
            [Address],
            symbol => symbol.IsMember(typeof(ConnectionInfo), Address) || symbol.IsMemberOrImplementation(typeof(IHttpConnectionFeature), Address)));

    [Fact]
    public void Nothing_in_the_API_reads_the_connections_address_but_the_resolver() =>
        Reads.ShouldAdmitOnlyTheListed("take the address from HttpContext.GetClientAddress()");

    [Fact]
    public void The_listed_readers_still_read_it() => Reads.ShouldHaveNoStaleEntry();

    [Theory]
    [InlineData("class C { string? M(HttpContext c) => c.Connection.RemoteIpAddress?.ToString(); }", true)]
    [InlineData("class C { object? M(HttpContext c) => c?.Connection?.RemoteIpAddress; }", true)]
    [InlineData("class C { object? M(ConnectionInfo c) { var a = c.RemoteIpAddress; return a; } }", true)]
    [InlineData("class C { bool M(HttpContext c) => c.Connection is { RemoteIpAddress: not null }; }", true)]
    [InlineData("class C { object? M(HttpContext c) => c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpConnectionFeature>()?.RemoteIpAddress; }", true)]
    [InlineData("using Nocturne.API.Extensions;\nclass C { object? M(HttpContext c) => c.GetClientAddress(); }", false)]
    [InlineData("class C { string M => \"from {RemoteIpAddress}\"; }", false)]
    [InlineData("class Row { public string? RemoteIpAddress { get; set; } } class C { string? M(Row r) => r.RemoteIpAddress; }", false)]
    public void DetectsAReadOfTheConnectionsAddress(string source, bool expected)
    {
        var found = Reads.FoundIn(new SourceFile("src/X.cs", source));

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected ? ["src/X.cs: C.M"] : []);
    }
}
