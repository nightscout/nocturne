using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Realtime;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V4.Realtime;

/// <summary>
/// What a classic socket may write is read from the forwarded credential's own scopes, never from the
/// body the bridge sends.
/// </summary>
[Trait("Category", "Unit")]
public class LegacySocketControllerTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private readonly RecordingCollection _treatments = new();

    private async Task<IActionResult?> Write(
        string socketEvent, string message, bool tenant = true, bool authenticated = true, params string[] scopes)
    {
        var httpContext = new DefaultHttpContext();
        if (tenant)
            httpContext.SetTenantContext(new TenantContext(Tenant, "sleepy", "Sleepy", IsActive: true, IsDemo: false));
        httpContext.SetAuthContext(new AuthContext
        {
            IsAuthenticated = authenticated,
            AuthType = authenticated ? AuthType.ApiKey : AuthType.None,
            TenantId = Tenant,
        });
        httpContext.SetGrantedScopes(Scope.Normalize(scopes));

        var controller = new LegacySocketController(new LegacySocketWriteService(
            [_treatments], new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            TimeProvider.System, NullLogger<LegacySocketWriteService>.Instance))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };

        var result = await controller.Write(
            new LegacySocketWrite(socketEvent, JsonDocument.Parse(message).RootElement, Authorized: true),
            CancellationToken.None);
        return result.Result;
    }

    private static string? Answer(IActionResult? result) =>
        result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeAssignableTo<JsonNode>().Subject.ToJsonString();

    [Fact]
    public async Task A_credential_that_may_not_write_treatments_is_not_permitted()
    {
        var result = await Write("dbAdd", """{"collection":"treatments","data":{"eventType":"Note"}}""", scopes: Scope.GlucoseRead);

        Answer(result).Should().Be("""{"result":"Not permitted"}""");
        _treatments.Added.Should().Be(0);
    }

    [Fact]
    public async Task An_unauthenticated_caller_is_not_permitted_whatever_scopes_it_holds()
    {
        var result = await Write(
            "dbAdd", """{"collection":"treatments","data":{"eventType":"Note"}}""", authenticated: false,
            scopes: Scope.FullAccess);

        Answer(result).Should().Be("""{"result":"Not permitted"}""");
        _treatments.Added.Should().Be(0);
    }

    [Fact]
    public async Task A_credential_that_writes_treatments_adds_one()
    {
        await Write("dbAdd", """{"collection":"treatments","data":{"eventType":"Note"}}""", scopes: Scope.TreatmentsReadWrite);

        _treatments.Added.Should().Be(1);
    }

    [Theory]
    [InlineData("dbAdd", """{"collection":"treatments","data":{"eventType":"Note"}}""", "added")]
    [InlineData("dbUpdate", """{"collection":"treatments","_id":"a","data":{"y":3}}""", """changed {"y":3} unset """)]
    [InlineData("dbUpdateUnset", """{"collection":"treatments","_id":"a","data":{"y":1}}""", """changed {} unset y""")]
    [InlineData("dbRemove", """{"collection":"treatments","_id":"a"}""", "removed a")]
    public async Task Each_event_makes_its_own_write(string socketEvent, string message, string write)
    {
        await Write(socketEvent, message, scopes: Scope.FullAccess);

        _treatments.Writes.Should().Equal(write);
    }

    [Fact]
    public async Task An_event_the_socket_does_not_write_with_is_a_bad_request()
    {
        (await Write("dbFind", """{"collection":"treatments"}""", scopes: Scope.FullAccess))
            .Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task A_long_unknown_event_is_quoted_within_the_bound()
    {
        var result = await Write(new string('e', 500), """{"collection":"treatments"}""", scopes: Scope.FullAccess);

        var problem = result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be($"Unknown classic socket event '{new string('e', 61)}...'.");
    }

    [Fact]
    public async Task A_write_with_no_tenant_is_forbidden()
    {
        (await Write("dbAdd", """{"collection":"treatments","data":{}}""", tenant: false, scopes: Scope.FullAccess))
            .Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        _treatments.Added.Should().Be(0);
    }

    [Fact]
    public void The_endpoint_answers_before_authorization_as_upstream_does()
    {
        typeof(LegacySocketController).GetMethod(nameof(LegacySocketController.Write))!
            .GetCustomAttributes(inherit: true).OfType<IAllowAnonymous>().Should().ContainSingle();
    }

    private sealed class RecordingCollection : ILegacySocketCollection
    {
        public int Added { get; private set; }

        public List<string> Writes { get; } = [];

        public string Name => LegacySocketConditions.Treatments;

        public string WireName(string key) => key;

        public Task<ILegacySocketDocument?> FindAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult<ILegacySocketDocument?>(
                new Found(this, id, JsonNode.Parse($$"""{"_id":"{{id}}","x":1,"y":2}""")!.AsObject()));

        public Task<IReadOnlyList<LegacySocketStored>> AddAsync(JsonObject document, CancellationToken cancellationToken)
        {
            Added++;
            Writes.Add("added");
            return Task.FromResult<IReadOnlyList<LegacySocketStored>>([new LegacySocketStored(document, Written: true)]);
        }

        public bool Permits(JsonObject? document, IReadOnlySet<string> writeScopes) => true;

        public Task RemoveAsync(string id, CancellationToken cancellationToken)
        {
            Writes.Add($"removed {id}");
            return Task.CompletedTask;
        }

        private sealed class Found(RecordingCollection collection, string id, JsonObject body) : ILegacySocketDocument
        {
            public JsonObject Body => body;

            public bool Permits(JsonObject? document, IReadOnlySet<string> writeScopes) => true;

            public Task<bool> ChangeAsync(
                JsonObject set, IReadOnlyCollection<string> unset, CancellationToken cancellationToken)
            {
                collection.Writes.Add($"changed {set.ToJsonString()} unset {string.Join(',', unset)}");
                return Task.FromResult(true);
            }

            public Task RemoveAsync(CancellationToken cancellationToken) => collection.RemoveAsync(id, cancellationToken);
        }
    }
}
