using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.CodeAnalysis.CSharp;
using Nocturne.API.Hubs;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The live <see cref="HttpContext"/> is safe to read only on the thread of the request or the hub
/// call it belongs to. Every type that takes an <see cref="IHttpContextAccessor"/> and every member
/// that reaches a connection's upgrade request (<c>GetHttpContext</c>, or the
/// <see cref="IHttpContextFeature"/> behind it) is pinned here, grouped by why it runs there, so a new
/// reader is a decision rather than an accident.
/// </summary>
/// <remarks>
/// Each use is bound: a mention under any name, a generic argument, a method group, a <c>using static</c>
/// call. It does not follow a reflection call. <see cref="HubConnectionRevalidator"/> is held to more: a
/// use of any pinned member counts as a read there, since the member reads the upgrade request for it.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class HttpContextReaderGuardTests
{
    private static readonly string[] AccessorConsumers =
    [
        // The request path: scoped or transient services that read the request they are resolved in.
        "src/API/Nocturne.API/Authorization/HasPermissionsRequirement.cs: HasPermissionsHandler",
        "src/API/Nocturne.API/Services/Auth/AuthAuditService.cs: AuthAuditService",
        "src/API/Nocturne.API/Services/CoachMarks/CoachMarkService.cs: CoachMarkService",
        "src/API/Nocturne.API/Reports/CustomReportRunner.cs: CustomReportRunner",
        "src/API/Nocturne.API/Reports/FlagFactEvaluator.cs: FlagFactEvaluator",
        "src/API/Nocturne.API/Reports/Goals/GoalJudge.cs: GoalJudge",
        "src/API/Nocturne.API/Reports/ReportCatalogue.cs: ReportCatalogue",
        "src/API/Nocturne.API/Reports/ReportRenderer.cs: ReportRenderer",
        "src/API/Nocturne.API/Services/Platform/AlexaService.cs: AlexaService",
        "src/API/Nocturne.API/Services/Platform/StatusService.cs: StatusService",
        "src/API/Nocturne.API/Services/TranslationDraftService.cs: TranslationDraftService",
    ];

    private static readonly string[] ConnectionRequestReaders =
    [
        // Admission: the connect that admits the connection, with its upgrade request in hand.
        "src/API/Nocturne.API/Hubs/TenantAwareHub.cs: TenantAwareHub.OnConnectedAsync",
        "src/API/Nocturne.API/Hubs/TenantHubFilter.cs: TenantHubFilter.OnConnectedAsync",

        // Hub invocation: a hub method, or a helper of the connection's own calls (connect, invocation,
        // disconnect). SignalR runs those one at a time while the transport holds the upgrade request
        // or its long-polling copy. Work off them reads what the connection holds instead
        // (HubConnectionReader.Held, HubAuthorizationState.Granted).
        "src/API/Nocturne.API/Hubs/AlertHub.cs: AlertHub.AnswerAllAsync",
        "src/API/Nocturne.API/Hubs/DataHub.cs: DataHub.Authorize",
        "src/API/Nocturne.API/Hubs/DataHub.cs: DataHub.LoadRetro",
        "src/API/Nocturne.API/Hubs/HomeAssistantHub.cs: HomeAssistantHub.Acknowledge",
        "src/API/Nocturne.API/Hubs/HomeAssistantHub.cs: HomeAssistantHub.CatchUpFailedDeliveriesAsync",
        "src/API/Nocturne.API/Hubs/HomeAssistantHub.cs: HomeAssistantHub.Subscribe",
        "src/API/Nocturne.API/Hubs/HubAuthorization.cs: HubAuthorizationState.Grant",
        "src/API/Nocturne.API/Hubs/HubAuthorization.cs: HubAuthorizationState.Resolve",
        "src/API/Nocturne.API/Hubs/HubConnectionActor.cs: HubConnectionActor.Of",
        "src/API/Nocturne.API/Hubs/HubConnectionActor.cs: HubConnectionActor.Record",
        "src/API/Nocturne.API/Hubs/HubConnectionReader.cs: HubConnectionReader.Of",
        "src/API/Nocturne.API/Hubs/HubWaitingConnections.cs: HubWaitingConnections.OnConnectedAsync",
        "src/API/Nocturne.API/Hubs/OverviewHub.cs: OverviewHub.Authorize",
        "src/API/Nocturne.API/Hubs/TenantAwareHub.cs: TenantAwareHub.TenantContext",
    ];

    private const string RevalidatorPath = "src/API/Nocturne.API/Hubs/HubConnectionRevalidator.cs";

    private static readonly AllowlistFence Consumers = new(
        "a type taking IHttpContextAccessor reads whichever request is current on its thread",
        AccessorConsumers,
        (compilation, source) => compilation.MembersNaming(source, [typeof(IHttpContextAccessor), typeof(HttpContextAccessor)], EnclosingMember.TypeOf, bases: true));

    private static readonly AllowlistFence Readers = new(
        "work off the connection's own calls reads what the connection holds",
        ConnectionRequestReaders,
        UpgradeRequestReads);

    private const string HubsNamespace = "Nocturne.API.Hubs.";

    private static readonly IReadOnlyList<(string Type, string Name)> PinnedMembers =
    [
        .. ConnectionRequestReaders
            .Select(entry => entry[(entry.IndexOf(": ", StringComparison.Ordinal) + 2)..].Split('.'))
            .Select(parts => (HubsNamespace + parts[^2], parts[^1])),
    ];

    /// <summary>What the revalidator may use: no upgrade request, and no pinned member, which reads one on its caller's behalf.</summary>
    private static readonly AllowlistFence RevalidatorReads = new(
        "the sweep runs off the connection's own calls, while the transport may be using the request",
        Array.Empty<string>(),
        (compilation, source) => source.Path != RevalidatorPath
            ? MemberUses.None
            : MemberUses.Of(
            [
                UpgradeRequestReads(compilation, source),
                compilation.MembersUsing(source, PinnedMembers.Select(member => member.Name).ToHashSet(), symbol => PinnedMembers.Any(member => symbol.IsMember(member.Type, member.Name))),
            ]));

    private static MemberUses UpgradeRequestReads(CSharpCompilation compilation, SourceFile source) => MemberUses.Of(
    [
        compilation.MembersUsing(
            source,
            [nameof(GetHttpContextExtensions.GetHttpContext)],
            symbol => symbol.IsMember(typeof(GetHttpContextExtensions), nameof(GetHttpContextExtensions.GetHttpContext))),
        compilation.MembersNaming(source, [typeof(IHttpContextFeature)], bases: true),
    ]);

    [Fact]
    public void OnlyThePinnedTypesTakeAnHttpContextAccessor() =>
        Consumers.ShouldAdmitOnlyTheListed("pin it here under the reason it is safe, or pass it what it needs");

    [Fact]
    public void EveryPinnedAccessorConsumerStillTakesOne() => Consumers.ShouldHaveNoStaleEntry();

    [Fact]
    public void OnlyThePinnedMembersReadAConnectionsUpgradeRequest() =>
        Readers.ShouldAdmitOnlyTheListed("pin a member here under the reason it is safe");

    [Fact]
    public void EveryPinnedReaderStillReadsOne() => Readers.ShouldHaveNoStaleEntry();

    [Fact]
    public void TheRevalidatorReadsNoUpgradeRequest()
    {
        RepoSources.Src.Should().ContainSingle(source => source.Path == RevalidatorPath);
        RevalidatorReads.ShouldAdmitOnlyTheListed("read what the connection holds (HubConnectionReader.Held, HubAuthorizationState.Granted)");
    }

    private const string Usings = "global using Microsoft.AspNetCore.SignalR; global using Microsoft.AspNetCore.Http.Connections.Features; global using Nocturne.API.Hubs;";

    [Theory]
    [InlineData("class C { C(IHttpContextAccessor a) { } }", "C")]
    [InlineData("class C(IHttpContextAccessor a) { object A => a; }", "C")]
    [InlineData("class C { private readonly IHttpContextAccessor _a = null!; }", "C")]
    [InlineData("class C { IHttpContextAccessor A { get; } = null!; }", "C")]
    [InlineData("class C { C(Microsoft.AspNetCore.Http.IHttpContextAccessor a) { } }", "C")]
    [InlineData("class O { class C { C(IHttpContextAccessor? a) { } } }", "O.C")]
    [InlineData("class C { void M(IServiceProvider p) { var a = p.GetRequiredService<IHttpContextAccessor>(); } }", "C")]
    [InlineData("class C { void M() { var a = new HttpContextAccessor(); } }", "C")]
    [InlineData("using Acc = Microsoft.AspNetCore.Http.IHttpContextAccessor; class C(Acc a) { object A => a; }", "C")]
    [InlineData("using Acc = Microsoft.AspNetCore.Http.IHttpContextAccessor; class C { void M(Acc a) { } }", "C")]
    [InlineData("using Acc = Microsoft.AspNetCore.Http.HttpContextAccessor; class C { void M() { new Acc(); } }", "C")]
    [InlineData("using Acc = Microsoft.AspNetCore.Http.HttpContext; class C { void M(Acc a) { } }", null)]
    [InlineData("class C { C(IHttp\\u0043ontextAccessor a) { } }", "C")]
    [InlineData("class C : HttpContextAccessor { }", "C")]
    [InlineData("class C { void M(IServiceCollection s) { s.AddHttpContextAccessor(); } }", null)]
    [InlineData("class C { void M(HttpContext c) { var r = c.Request; } }", null)]
    [InlineData("class C { void M() { } } // IHttpContextAccessor", null)]
    [InlineData("namespace Mine { interface IHttpContextAccessor; class C { C(IHttpContextAccessor a) { } } }", null)]
    public void FindsTheAccessorConsumer(string source, string? expected) => Finds(Consumers, "src/X.cs", source, expected);

    /// <summary>An alias in another file reaches a file that never writes the type's name.</summary>
    [Fact]
    public void FindsAConsumerThroughAGlobalAlias() =>
        Consumers.FoundIn(
                new SourceFile("src/X.cs", "class C { C(Acc a) { } }"), "global using Acc = Microsoft.AspNetCore.Http.IHttpContextAccessor;")
            .Members.Should().Equal("src/X.cs: C");

    [Theory]
    [InlineData("class C { void M(HubCallerContext c) { var h = c.GetHttpContext(); } }", "C.M")]
    [InlineData("class C { void M(HubCallerContext? c) { var h = c?.GetHttpContext(); } }", "C.M")]
    [InlineData("class C { HubCallerContext Context = null!; object P => Context.GetHttpContext()!.RequestServices; }", "C.P")]
    [InlineData("class C { void M(HubCallerContext c) { var h = GetHttpContextExtensions.GetHttpContext(c); } }", "C.M")]
    [InlineData("using static Microsoft.AspNetCore.SignalR.GetHttpContextExtensions; class C { void M(HubCallerContext c) { var h = c.GetHttpContext(); } }", "C.M")]
    [InlineData("class C { void M(IEnumerable<HubCallerContext> c) { var h = c.Select(GetHttpContextExtensions.GetHttpContext); } }", "C.M")]
    [InlineData("class C { void M(HubCallerContext c) { var h = c.Features.Get<IHttpContextFeature>(); } }", "C.M")]
    [InlineData("using F = Microsoft.AspNetCore.Http.Connections.Features.IHttpContextFeature; class C { void M(HubCallerContext c) { var h = c.Features.Get<F>(); } }", "C.M")]
    [InlineData("class C { void M(HubCallerContext c) { var h = c.Get\\u0048ttpContext(); } }", "C.M")]
    [InlineData("class C : IHttpContextFeature { }", "C.(type)")]
    [InlineData("class C { void M(HubCallerContext c) { var i = c.Items; } }", null)]
    [InlineData("class C { void M(Microsoft.AspNetCore.Mvc.ControllerBase c) { var h = c.HttpContext; } }", null)]
    [InlineData("class Other { public void GetHttpContext() { } } class C { void M(Other o) => o.GetHttpContext(); }", null)]
    public void FindsTheUpgradeRequestReader(string source, string? expected) => Finds(Readers, "src/X.cs", source, expected);

    [Theory]
    [InlineData("class C { void M(HubCallerContext c) { HubAuthorizationState.Resolve(c); } }", "C.M")]
    [InlineData("class C { void M(HubCallerContext c) { HubConnectionReader.Of(c); } }", "C.M")]
    [InlineData("class C { void M(HubCallerContext c) { Nocturne.API.Hubs.HubConnectionActor.Record(c, null!); } }", "C.M")]
    [InlineData("class C { void M(HubCallerContext c) { global::Nocturne.API.Hubs.HubAuthorizationState.Grant(c); } }", "C.M")]
    [InlineData("class C { void Use(Delegate d) { } void M() { Use(HubAuthorizationState.Resolve); } }", "C.M")]
    [InlineData("using R = Nocturne.API.Hubs.HubConnectionReader; class C { void M(HubCallerContext c) { R.Of(c); } }", "C.M")]
    [InlineData("using static Nocturne.API.Hubs.HubConnectionReader; class C { void M(HubCallerContext c) { Of(c); } }", "C.M")]
    [InlineData("class C { void M(HubCallerContext c) { c.GetHttpContext(); } }", "C.M")]
    [InlineData("class C { void M(HubCallerContext c) { HubConnectionReader.Held(c); HubAuthorizationState.Granted(c); } }", null)]
    [InlineData("class Other { public void Resolve() { } public static void Of(object o) { } } class C { void M(Other c) { c.Resolve(); Other.Of(c); } }", null)]
    public void FindsACallToAPinnedReader(string source, string? expected) => Finds(RevalidatorReads, RevalidatorPath, source, expected);

    [Fact]
    public void ANameTheScanCannotBindIsReported() =>
        Readers.FoundIn(new SourceFile("src/X.cs", "class C { object M(Missing m) => m.GetHttpContext(); }")).Unbound.Should().ContainSingle();

    private static void Finds(AllowlistFence fence, string path, string source, string? expected)
    {
        var found = fence.FoundIn(new SourceFile(path, source), Usings);

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected is null ? [] : [$"{path}: {expected}"]);
    }
}
