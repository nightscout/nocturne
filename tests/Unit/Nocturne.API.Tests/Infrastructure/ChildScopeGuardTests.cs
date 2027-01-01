using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A DI scope opened in code reads as no one: not a share and not history-clamped, and the clamp fails
/// open. Work done for a caller opens its scope with
/// <see cref="TenantJobScope.OpenFor(IServiceProvider, TenantReader, string)"/>, which carries the
/// caller's <see cref="TenantReader"/>, and is not checked here. Every other scope is limited to the
/// members listed here, each for the reason its group gives: a raw <c>CreateScope</c> or
/// <c>CreateAsyncScope</c>, a <see cref="TenantJobScope.Open(IServiceProvider, TenantContext?, string)"/>,
/// or a use of a method, property or field that returns a scope it opened one of those ways, so a helper does not hide
/// its callers. An entry names the file and the member the call sits in, so a new method in a listed
/// file is not covered by its neighbour.
/// </summary>
/// <remarks>
/// Each use is bound, so the receiver of a helper is known and an alias or a <c>using static</c> counts. It
/// does not follow a delegate handed on or a reflection call.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ChildScopeGuardTests
{
    private const string Seam = "src/Infrastructure/Nocturne.Infrastructure.Data/Services/TenantJobScope.cs";

    private static readonly string[] RawScopeMethods =
        [nameof(ServiceProviderServiceExtensions.CreateScope), nameof(ServiceProviderServiceExtensions.CreateAsyncScope)];

    private static readonly string[] Allowed =
    [
        // The seam.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/TenantJobScope.cs: TenantJobScope.Open",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/TenantJobScope.cs: TenantJobScope.OpenFor",

        // Startup, hosted services and operator commands: no caller is waiting on them.
        "src/API/Nocturne.API/Program.cs: GlobalStatement",
        "src/API/Nocturne.API/Hubs/HubConnectionRevalidator.cs: HubConnectionRevalidator.RevalidateAsync",
        "src/API/Nocturne.API/Services/Alerts/AlertRuleConditionAuditService.cs: AlertRuleConditionAuditService.ExecuteAsync",
        "src/API/Nocturne.API/Services/Auth/AuthorizationSeedService.cs: AuthorizationSeedService.StartAsync",
        "src/API/Nocturne.API/Services/Auth/OidcClientSecrets.cs: OidcClientSecrets.CheckStoredAsync",
        "src/API/Nocturne.API/Services/Auth/OidcProviderService.cs: OidcProviderService.SyncConfigProvidersAsync",
        "src/API/Nocturne.API/Services/BackgroundServices/DemoServiceHealthMonitor.cs: DemoServiceHealthMonitor.CleanupDemoDataAsync",
        "src/API/Nocturne.API/Services/BackgroundServices/NightscoutConnectorBackgroundService.cs: NightscoutConnectorBackgroundService.StartListenerCoreAsync",
        "src/API/Nocturne.API/Services/BackgroundServices/NocturneRemoteConnectorBackgroundService.cs: NocturneRemoteConnectorBackgroundService.StartListenerForTenantAsync",
        "src/API/Nocturne.API/Services/Chat/ChatIdentityPendingLinkCleanupService.cs: ChatIdentityPendingLinkCleanupService.SweepAsync",
        "src/API/Nocturne.API/Services/Connectors/Tandem/TandemDedupeSnapshotsCommand.cs: TandemDedupeSnapshotsCommand.RunAsync",
        "src/API/Nocturne.API/Services/Connectors/Tandem/TandemRedateCommand.cs: TandemRedateCommand.RunAsync",
        "src/API/Nocturne.API/Services/Database/DatabaseStartup.cs: DatabaseStartup.Production",
        "src/API/Nocturne.API/Services/Health/GoogleHealth/GoogleHealthWorker.cs: GoogleHealthWorker.ProcessRequestsAsync",
        "src/API/Nocturne.API/Services/Health/GoogleHealth/GoogleHealthWorker.cs: GoogleHealthWorker.SyncTenantAsync",
        "src/API/Nocturne.API/Services/Health/GoogleHealth/PostgresGoogleHealthGrantHolders.cs: PostgresGoogleHealthGrantHolders.AdoptAsync",
        "src/API/Nocturne.API/Services/Jobs/JobScheduler.cs: JobScheduler.RunAsync",
        "src/API/Nocturne.API/Services/Migration/MigrationStartupService.cs: MigrationStartupService.NotifyIfPendingAsync",
        "src/API/Nocturne.API/Services/Notifications/OwnerNotices.cs: OwnerNotices.ReconcilePlatformAdminsAsync",
        "src/API/Nocturne.API/Services/Platform/InstanceKey/InstanceKeyChangeService.cs: InstanceKeyChangeService.ReconcilePlatformAsync",
        "src/API/Nocturne.API/Services/Platform/InstanceKey/InstanceKeyChangeService.cs: InstanceKeyChangeService.ReconcileTenantAsync",
        "src/API/Nocturne.API/Services/Connectors/ConnectorOwnerNoticeJob.cs: ConnectorOwnerNoticeJob.NotifyOwnersAsync",
        "src/API/Nocturne.API/Services/Platform/Releases/ReleaseNoticeJob.cs: ReleaseNoticeJob.NotifyOwnersAsync",
        "src/API/Nocturne.API/Services/Telemetry/UsageReportComposer.cs: UsageReportComposer.UploadersOfAsync",
        "src/API/Nocturne.API/Services/Alerts/RelayDeliveryWatch.cs: RelayDeliveryWatch.CheckAsync",
        "src/API/Nocturne.API/Services/Notifications/HeldAlarms.cs: HeldAlarms.SendAtEndAsync",
        "src/API/Nocturne.API/Services/Relay/RelayDiscordNoticeSweep.cs: RelayDiscordNoticeSweep.ClearLinkedAsync",
        "src/API/Nocturne.API/Services/Relay/RelayDiscordNoticeSweep.cs: RelayDiscordNoticeSweep.OpenTenantScope",
        "src/API/Nocturne.API/Services/Relay/RelayDiscordNoticeSweep.cs: RelayDiscordNoticeSweep.SweepAsync",
        "src/API/Nocturne.API/Services/Relay/RelayEndingNoticeJob.cs: RelayEndingNoticeJob.CheckAsync",
        "src/API/Nocturne.API/Services/Relay/RelayEndingNoticeJob.cs: RelayEndingNoticeJob.RecipientsAsync",
        "src/API/Nocturne.API/Services/Relay/RelayOutageNoticeJob.cs: RelayOutageNoticeJob.NotifyAsync",
        "src/API/Nocturne.API/Services/Seeding/SampleDataLiveFeedService.cs: SampleDataLiveFeedService.AdvanceAllAsync",
        "src/API/Nocturne.API/Services/V4/RawMmolProfileNotifier.cs: RawMmolProfileNotifier.NotifyAsync",

        // Credential and identity lookups: subjects, grants, memberships and guest links, which no
        // category or history policy narrows.
        "src/API/Nocturne.API/Hubs/HubCredentialVerifier.cs: HubCredentialVerifier.GuestSessionAsync",
        "src/API/Nocturne.API/Middleware/AuthenticationMiddleware.cs: AuthenticationMiddleware.InvokeAsync",
        "src/API/Nocturne.API/Middleware/Handlers/GuestSessionHandler.cs: GuestSessionHandler.AuthenticateAsync",
        "src/API/Nocturne.API/Middleware/Handlers/SessionBearerHandler.cs: SessionBearerHandler.AuthenticateAsync",
        "src/API/Nocturne.API/Middleware/Handlers/OAuthAccessTokenHandler.cs: OAuthAccessTokenHandler.AuthenticateAsync",
        "src/API/Nocturne.API/Middleware/Handlers/PlatformAccessCookieHandler.cs: PlatformAccessCookieHandler.AuthenticateAsync",
        "src/API/Nocturne.API/Middleware/Handlers/SessionCookieHandler.cs: SessionCookieHandler.AuthenticateAsync",

        // A count of the sites of the server, which returns nothing of any of them.
        "src/API/Nocturne.API/Multitenancy/PrivateAddressRule.cs: PrivateAddressRule.HasOneSiteAsync",

        // Job and connector bookkeeping: job runs, migration sources, sync cursors and locks, none of
        // them time-series.
        "src/API/Nocturne.API/Services/Connectors/ConnectorCursorResetJobService.cs: ConnectorCursorResetJobService.StartResetAsync",
        "src/API/Nocturne.API/Services/Health/GoogleHealth/GoogleHealthCoordinator.cs: GoogleHealthCoordinator.PendingTenantsAsync",
        "src/API/Nocturne.API/Services/Health/GoogleHealth/GoogleHealthCoordinator.cs: GoogleHealthCoordinator.ReadAsync",
        "src/API/Nocturne.API/Services/Health/GoogleHealth/GoogleHealthCoordinator.cs: GoogleHealthCoordinator.WriteAsync",
        "src/API/Nocturne.API/Services/Migration/MigrationJobService.cs: MigrationJob.PersistSnapshotAsync",

        // A share's zone and timezone timeline, which no category governs and every local-day report
        // needs. Each returns only the zone id or the timeline's entries.
        "src/API/Nocturne.API/Services/Analytics/ShareClockReader.cs: ShareClockReader.ReadTimelineAsync",
        "src/API/Nocturne.API/Services/Analytics/ShareClockReader.cs: ShareClockReader.ReadZoneAsync",

        // The scheduled rate that divides an extended bolus, so a share gets the basal and the bolus its owner does. It
        // returns the rate at the starts asked for, and nothing else of the schedule.
        "src/API/Nocturne.API/Services/Analytics/ExtendedBolusSchedule.cs: ExtendedBolusSchedule.RatesAtAsync",

        // Which source of steps or heart rate owns a day, which depends on the whole day, the zone and the settings. Each
        // returns when a source is hidden, or the name and the newest time of each source whose newest record the caller
        // sees too. Neither returns a record.
        "src/API/Nocturne.API/Services/Health/HealthSourceRule.cs: HealthSourceRule.HiddenAsync",
        "src/API/Nocturne.API/Services/Health/HealthSourceRule.cs: HealthSourceRule.ListAsync",

        // What a live event or a write-back says of a document two writes overlapped on. It goes to clients and upstream,
        // as the events of both writes do, and the caller is answered nothing of it.
        "src/API/Nocturne.API/Services/Realtime/ServedDocuments.cs: ServedDocuments.ReadAsync",

        // Which CGM is the primary, so a share is shown the current glucose the members are. It returns only the
        // device's id, which the readings a share sees already carry.
        "src/API/Nocturne.API/Services/Glucose/PrimaryCgm.cs: PrimaryCgm.InUseAsync",

        // Work a request starts that returns nothing it read. It writes as the system, and the caller
        // reads what it wrote back under the caller's own policies. Read as the caller, a sync or an
        // inference would take the rows the caller cannot see for missing ones.
        "src/API/Nocturne.API/Controllers/Authentication/PasskeyController.cs: PasskeyController.AccessRequestComplete",
        "src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs: DevAdminController.SyncAll",
        "src/API/Nocturne.API/Middleware/Handlers/ApiKeyHandler.cs: ApiKeyHandler.SendRotationNudgeAsync",
        "src/API/Nocturne.API/Services/Alerts/AlertFactEvaluationScheduler.cs: AlertFactEvaluationScheduler.RunAsync",
        "src/API/Nocturne.API/Services/Alerts/WebhookFollowUps.cs: WebhookFollowUps.TellAsync",
        "src/API/Nocturne.API/Services/Auth/AccountLinkService.cs: RecoveryLinkRequests.RequestAsync",
        "src/API/Nocturne.API/Services/Auth/RefusedKeys/RefusedKeyReporter.cs: RefusedKeyReporter.NameAsync",
        "src/API/Nocturne.API/Services/Auth/RefusedKeys/RefusedKeyReporter.cs: RefusedKeyReporter.SendNoticeAsync",
        "src/API/Nocturne.API/Services/Auth/ShareLinkRotatedNotifier.cs: ShareLinkRotatedNotifier.NotifyAsync",
        "src/API/Nocturne.API/Services/Connectors/ConnectorSyncService.cs: ConnectorSyncService.RunAsync",
        "src/API/Nocturne.API/Services/Demo/DemoTenantService.cs: DemoTenantService.WriteGoalsAsync",
        "src/API/Nocturne.API/Services/Devices/SensorSessionInferenceRunner.cs: SensorSessionInferenceRunner.RunAsync",
        "src/API/Nocturne.API/Services/Identity/SiteNotices.cs: SiteNotices.RunAsync",
        "src/API/Nocturne.API/Services/Migration/MigrationJobService.cs: MigrationJob.CreateTenantScope",
        "src/API/Nocturne.API/Services/Migration/MigrationJobService.cs: MigrationJob.ExecuteApiMigrationAsync",
        "src/API/Nocturne.API/Services/Migration/MigrationJobService.cs: MigrationJob.ExecuteMongoMigrationAsync",
        "src/API/Nocturne.API/Services/Migration/MigrationJobService.cs: MigrationJob.MigrateMongoDecomposedCollectionAsync",
        "src/API/Nocturne.API/Services/Migration/MigrationJobService.cs: MigrationJob.MigratePagedCollectionAsync",
        "src/API/Nocturne.API/Services/Migration/MigrationJobService.cs: MigrationJob.MigrateProfilesViaApiAsync",
        "src/API/Nocturne.API/Services/Migration/MigrationJobService.cs: MigrationJob.TransformProfileAsync",
        "src/API/Nocturne.API/Services/Profiles/ProfileMoveStamper.cs: ProfileMoveStamper.RunAsync",
        "src/API/Nocturne.API/Services/Seeding/SampleDataSeeder.cs: SampleDataSeeder.SeedInTenantScopeAsync",
        "src/API/Nocturne.API/Services/V4/LoopClosedLoopStamper.cs: LoopClosedLoopStamper.RunAsync",
        "src/API/Nocturne.API/Services/V4/TempBasalRateReresolver.cs: TempBasalRateReresolver.RunAsync",
        "src/API/Nocturne.API/Services/WriteBack/DetachedUpstreamSend.cs: DetachedUpstreamSend.RunAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/DemoDataPurgeRepository.cs: DemoDataPurgeRepository.ReportInTenantAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/DemoDataPurgeRepository.cs: DemoDataPurgeRepository.KeepHeldInTenantAsync",

        // A history-clamped writer's re-send replaces the stored record as an unclamped one's does. The scope
        // reads the rows the clamp hides only to decide what to drop, settle or match; it answers nothing
        // but the writer's own legacy ids and the tables that lost rows, and the match of a re-send without an
        // id is written under the matched treatment's id (TreatmentService.HiddenMatchEcho).
        "src/API/Nocturne.API/Services/V4/TreatmentDecomposer.cs: TreatmentDecomposer.DropAbsentAsync",
        "src/API/Nocturne.API/Services/Treatments/TreatmentService.cs: TreatmentService.FindHiddenAsync",
        // The settle of the pump suspensions after a delete, a move or a new type of a pump record, in the same way.
        "src/API/Nocturne.API/Services/V4/TreatmentDecomposer.cs: TreatmentDecomposer.SettleAsNoOneAsync",
        // The settle of the profile activations another had ended, after it was removed, ended or moved.
        "src/API/Nocturne.API/Services/ProfileActivations/ProfileActivationWriter.cs: ProfileActivationWriter.SettleAsNoOneAsync",

        // What the clamp hides of a treatment another write overlapped goes into the document upstream holds, and never into
        // the answer.
        "src/API/Nocturne.API/Services/Treatments/TreatmentService.cs: TreatmentService.ReadingForUpstreamAsync",

        // Reads what every client of the tenant holds around rows a history-clamped caller deletes or restores, to
        // send them the difference; the caller is answered nothing of it.
        "src/API/Nocturne.API/Services/Treatments/ServedRowChanges.cs: ServedRowChanges.ReadAsync",

        // Whether a write reaches a stored profile switch the clamp hides, which decides the scope it needs.
        // Only that yes or no leaves the scope.
        "src/API/Nocturne.API/Services/Treatments/TreatmentService.cs: TreatmentService.ReachesAProfileSwitchAsync",

        // Notices a sender outside the tenant puts in members' trays. The operator's request has no
        // tenant of its own to read as; each returns only the ids of the notices the sender wrote.
        "src/API/Nocturne.API/Services/Notifications/External/ExternalNotificationService.cs: ExternalNotificationService.SendAsync",
        "src/API/Nocturne.API/Services/Notifications/External/ExternalNotificationService.cs: ExternalNotificationService.WithdrawAsync",
    ];

    private static readonly Lazy<IReadOnlyDictionary<SyntaxTree, List<Opening>>> Openings = new(() => OpeningsIn(RepoCompilation.Under("src"), RepoSources.Src));

    private static readonly AllowlistFence Openers = new(
        "work done for a caller opens its scope with TenantJobScope.OpenFor(TenantReader.Of(...))",
        Allowed,
        (_, source) => Members(source, Openings.Value));

    [Fact]
    public void OnlyTheAllowlistOpensAScopeThatReadsAsNoOne() =>
        Openers.ShouldAdmitOnlyTheListed("allowlist a scope that reads as no one here deliberately, under the reason it fits");

    [Fact]
    public void EveryAllowlistEntryStillOpensOne() => Openers.ShouldHaveNoStaleEntry();

    [Theory]
    [InlineData("class C { void M(IServiceProvider p) { using var s = p.CreateScope(); } }", "C.M")]
    [InlineData("class C { async Task M(IServiceScopeFactory f) { await using var s = f.CreateAsyncScope(); } }", "C.M")]
    [InlineData("class C { void M(IServiceScopeFactory f) { using var s = f.CreateScope(); } }", "C.M")]
    [InlineData("class C { void M(IServiceProvider? p) { using var s = p?.CreateScope(); } }", "C.M")]
    [InlineData("class C { void M(IServiceProvider p) { var s = TenantJobScope.Open(p, null, \"a\"); } }", "C.M")]
    [InlineData("class C { void M(IServiceProvider p) { var s = global::Nocturne.Infrastructure.Data.Services.TenantJobScope.Open(p, null, \"a\"); } }", "C.M")]
    [InlineData("using Jobs = Nocturne.Infrastructure.Data.Services.TenantJobScope; class C { void M(IServiceProvider p) { var s = Jobs.Open(p, null, \"a\"); } }", "C.M")]
    [InlineData("using static Nocturne.Infrastructure.Data.Services.TenantJobScope; class C { void M(IServiceProvider p) { var s = Open(p, null, \"a\"); } }", "C.M")]
    [InlineData("using static Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions; class C { void M(IServiceProvider p) { using var s = p.CreateScope(); } }", "C.M")]
    [InlineData("class C { void M(IServiceProvider p) { using var s = ServiceProviderServiceExtensions.CreateScope(p); } }", "C.M")]
    [InlineData("class C { Func<IServiceScope> M(IServiceProvider p) => p.CreateScope; }", "C.M")]
    [InlineData("class C { void M(IServiceScopeFactory f) { Task.Run(async () => { await using var s = f.CreateAsyncScope(); }); } }", "C.M")]
    [InlineData("class O { class C { IServiceProvider p = null!; IServiceScope P => p.CreateScope(); } }", "O.C.P")]
    [InlineData("class C { IServiceProvider p = null!; IServiceScope Helper() => p.CreateScope(); void M() { using var s = Helper(); } }", "C.Helper,C.M")]
    [InlineData("class C { IServiceProvider p = null!; AsyncServiceScope Helper() => TenantJobScope.Open(p, null, \"a\"); void M() { using var s = this.Helper(); } }", "C.Helper,C.M")]
    [InlineData("class C { IServiceProvider p = null!; Task<AsyncServiceScope> Inner() => Task.FromResult(p.CreateAsyncScope()); Task<AsyncServiceScope> Outer() => Inner(); async Task M() { await using var s = await Outer(); } }", "C.Inner,C.M,C.Outer")]
    [InlineData("class C { IServiceProvider p = null!; IServiceScope Scope => p.CreateScope(); void M() { using var s = Scope; } }", "C.M,C.Scope")]
    [InlineData("class C { static IServiceProvider p = null!; static readonly Func<IServiceScope> Make = () => p.CreateScope(); void M() { using var s = Make(); } }", "C.M,C.Make")]
    [InlineData("class C { IServiceProvider p = null!; public IServiceScope Helper() => p.CreateScope(); } class D { void Helper() { } void M() { Helper(); } }", "C.Helper")]
    [InlineData("class C { IServiceProvider p = null!; public IServiceScope Helper() => p.CreateScope(); } class D { void M(C c) { using var s = c.Helper(); } }", "C.Helper,D.M")]
    [InlineData("class C { IServiceProvider p = null!; public IServiceScope Helper() => p.CreateScope(); } class Other { public void Helper() { } } class D { void M(Other o) { o.Helper(); } }", "C.Helper")]
    [InlineData("interface I { IServiceScope Make(); } class C : I { IServiceProvider p = null!; public IServiceScope Make() => p.CreateScope(); } class D { void M(I i) { using var s = i.Make(); } }", "C.Make,D.M")]
    [InlineData("interface I { IServiceScope Make(); } class B { IServiceProvider p = null!; public IServiceScope Make() => p.CreateScope(); } class X : B, I { } class D { void M(I i) { using var s = i.Make(); } }", "B.Make,D.M")]
    [InlineData("abstract class B { public abstract IServiceScope Make(); } class C : B { IServiceProvider p = null!; public override IServiceScope Make() => p.CreateScope(); } class D { void M(B b) { using var s = b.Make(); } }", "C.Make,D.M")]
    [InlineData("class C { void M(IServiceProvider p) { using var s = p.Create\\u0053cope(); } }", "C.M")]
    [InlineData("class C { void M(IServiceProvider p, TenantReader r) { var s = TenantJobScope.OpenFor(p, r, \"a\"); } }", null)]
    [InlineData("class C { void M(string path) { var s = File.Open(path, FileMode.Open); } }", null)]
    [InlineData("class C { void Open(string path) { } void M(string path) { Open(path); } }", null)]
    [InlineData("class Mine { public void CreateScope() { } } class C { void M(Mine m) => m.CreateScope(); }", null)]
    public void FindsTheOpeningMember(string source, string? expected)
    {
        var found = FoundIn(source);

        found.Unbound.Should().BeEmpty();
        found.Members.Order(StringComparer.Ordinal).Should().Equal(expected is null ? [] : expected.Split(',').Select(member => $"src/X.cs: {member}"));
    }

    [Theory]
    [InlineData("class C { object M(Missing m) => m.CreateScope(); }")]
    [InlineData("class C { object M(IServiceProvider p) => Missing.Open(p, null, \"a\"); }")]
    [InlineData("class C { IServiceProvider p = null!; public IServiceScope Helper() => p.CreateScope(); } class D { object M(Missing m) => m.Helper(); }")]
    public void ANameTheScanCannotBindIsReported(string source) => FoundIn(source).Unbound.Should().ContainSingle();

    private static MemberUses FoundIn(string source)
    {
        var file = new SourceFile("src/X.cs", source);
        return Members(file, OpeningsIn(
            RepoCompilation.BesideTheApi(file, "global using Nocturne.Core.Contracts.Multitenancy; global using Nocturne.Infrastructure.Data.Services;"), [file]));
    }

    /// <summary>A name that opens a scope, or, with <paramref name="Bound"/> false, one the model cannot bind that may.</summary>
    private sealed record Opening(SimpleNameSyntax Name, bool Bound);

    private static MemberUses Members(SourceFile source, IReadOnlyDictionary<SyntaxTree, List<Opening>> openings)
    {
        var here = openings.GetValueOrDefault(source.Tree) ?? [];
        return new(
            [.. here.Where(opening => opening.Bound).Select(opening => $"{source.Path}: {EnclosingMember.Of(opening.Name)}").Distinct()],
            [.. here.Where(opening => !opening.Bound).Select(opening => $"{source.Path}: {EnclosingMember.Of(opening.Name)}")]);
    }

    /// <summary>
    /// Every use, a call or a method group, of a raw scope method, of <c>TenantJobScope.Open</c> or of a helper: a
    /// method, property or field outside the seam that returns a scope and opens it, found to a fixed point
    /// so a helper over a helper is one too.
    /// </summary>
    private static IReadOnlyDictionary<SyntaxTree, List<Opening>> OpeningsIn(CSharpCompilation compilation, IReadOnlyList<SourceFile> sources)
    {
        var openings = new Dictionary<SyntaxTree, List<Opening>>();
        var helpers = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var names = RawScopeMethods.Append(nameof(TenantJobScope.Open)).ToHashSet(StringComparer.Ordinal);

        for (var first = true; names.Count > 0; first = false)
        {
            var found = sources.AsParallel()
                .Where(source => source.MayName(names))
                .SelectMany(source => Uses(source.Tree, first))
                .ToList();

            names.Clear();
            foreach (var opening in found)
            {
                if (!openings.TryGetValue(opening.Name.SyntaxTree, out var here))
                    openings[opening.Name.SyntaxTree] = here = [];
                here.Add(opening);

                if (opening.Bound && HelperAround(opening.Name) is { } helper)
                    names.UnionWith(WithDeclarations(compilation, helper).Where(helpers.Add).Select(declared => declared.Name[(declared.Name.LastIndexOf('.') + 1)..]));
            }
        }

        return openings;

        IEnumerable<Opening> Uses(SyntaxTree tree, bool openers)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>().Where(name => names.Contains(name.Identifier.ValueText)))
            {
                var symbol = model.BoundLoosely(name);
                if (symbol is null && (!SymbolMatching.IsUnreferenced(tree) || RawScopeMethods.Contains(name.Identifier.ValueText)))
                    yield return new Opening(name, Bound: false);
                else if (symbol is not null && (openers ? OpensAScope(symbol) : helpers.Contains(symbol.OriginalDefinition)))
                    yield return new Opening(name, Bound: true);
            }
        }

        ISymbol? HelperAround(SimpleNameSyntax name)
        {
            if (name.SyntaxTree.FilePath == Seam)
                return null;

            var model = compilation.GetSemanticModel(name.SyntaxTree);
            return name.Ancestors().Select(node => node switch
                {
                    MethodDeclarationSyntax method => model.GetDeclaredSymbol(method),
                    PropertyDeclarationSyntax property => (ISymbol?)model.GetDeclaredSymbol(property),
                    VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax } field => model.GetDeclaredSymbol(field),
                    _ => null,
                })
                .FirstOrDefault(member => member is not null) is { } member && ReturnsScope(member) ? member.OriginalDefinition : null;
        }
    }

    /// <summary>
    /// A helper with the members it overrides or implements, through which it is called too. A derived type can
    /// implement an interface with a helper it inherits.
    /// </summary>
    private static IEnumerable<ISymbol> WithDeclarations(CSharpCompilation compilation, ISymbol helper)
    {
        for (var member = helper; member is not null; member = member switch
        {
            IMethodSymbol method => method.OverriddenMethod,
            IPropertySymbol property => property.OverriddenProperty,
            _ => null,
        })
            yield return member.OriginalDefinition;

        var holders = compilation.GetSymbolsWithName(_ => true, SymbolFilter.Type).OfType<INamedTypeSymbol>()
            .Where(type => type.TypeKind is TypeKind.Class or TypeKind.Struct && DerivesFrom(type, helper.ContainingType));

        foreach (var declared in holders.SelectMany(type => type.AllInterfaces.SelectMany(implemented => implemented.GetMembers())
                     .Where(member => SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(member)?.OriginalDefinition, helper.OriginalDefinition))))
            yield return declared.OriginalDefinition;
    }

    private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol ancestor)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, ancestor.OriginalDefinition))
                return true;
        }

        return false;
    }

    private static bool OpensAScope(ISymbol symbol) =>
        RawScopeMethods.Any(method => symbol.IsMember(typeof(ServiceProviderServiceExtensions), method))
        || symbol.IsMemberOrImplementation(typeof(IServiceScopeFactory), nameof(IServiceScopeFactory.CreateScope))
        || symbol.IsMember(typeof(TenantJobScope), nameof(TenantJobScope.Open));

    private static bool ReturnsScope(ISymbol member) => HoldsScope(member switch
    {
        IMethodSymbol method => method.ReturnType,
        IPropertySymbol property => property.Type,
        IFieldSymbol field => field.Type,
        _ => null,
    });

    private static bool HoldsScope(ITypeSymbol? type) =>
        type.Is(typeof(IServiceScope)) || type.Is(typeof(AsyncServiceScope))
        || type is INamedTypeSymbol { TypeArguments: var arguments } && arguments.Any(HoldsScope);
}
