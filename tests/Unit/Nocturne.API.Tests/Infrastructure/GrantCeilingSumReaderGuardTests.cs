using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>GetGrantedScopes</c>, <c>IsCallerHistoryClamped</c>, <c>CallerAccessEndsAt</c> and
/// <c>ICategoryReadContext.IsHistoryClamped</c> read the sum of a member's reasons, a team's included.
/// What a member gives anyone else is bounded by their direct reason alone
/// (<c>HttpContextExtensions.CallerGrantCeiling</c>), so every file that reads the sum is pinned here
/// with why it may, and the sites that give to others may read none of them, nor the sum through
/// <c>HasScope</c>, <c>HasPermission</c>, <c>IsSuperuser</c>, the credential's own
/// <c>AuthContext.Scopes</c> or <c>RequestMembership.Of</c>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class GrantCeilingSumReaderGuardTests
{
    private static readonly string[] SumReaders =
    [
        nameof(HttpContextExtensions.GetGrantedScopes), nameof(HttpContextExtensions.IsCallerHistoryClamped),
        nameof(HttpContextExtensions.CallerAccessEndsAt),
    ];

    /// <summary>
    /// The property that reads the sum. A method of the same name (<c>MemberScopeResolver.IsHistoryClamped</c>) only
    /// computes, and a property of the same name on a response (<c>ShareLinkDto.CallerAccessEndsAt</c>) is no reader.
    /// </summary>
    private const string SumProperty = nameof(ICategoryReadContext.IsHistoryClamped);

    /// <summary>What reads the sum through another name.</summary>
    private static readonly string[] SumAliases =
    [
        nameof(HttpContextExtensions.HasScope), nameof(HttpContextExtensions.HasPermission), nameof(HttpContextExtensions.IsSuperuser),
    ];

    private enum Reads
    {
        /// <summary>Decides what the caller may read or do on the site, which the sum governs.</summary>
        AccessCheck,

        /// <summary>Bounds a credential the caller holds, which every request intersects with the live membership.</summary>
        OwnCredential,

        /// <summary>Stamps what the caller makes with the end of their access, so it stops when they lose it.</summary>
        LivesWithSum,

        /// <summary>Hands the credential's scopes on for a check made against another site's direct reason.</summary>
        ApproverCredential,

        /// <summary>Defines the readers, or builds the ceiling from them.</summary>
        Accessor,

        /// <summary>
        /// Reads the sum for a caller who must hold <c>*</c>, which only a direct reason can hold (a team
        /// reason is data only), and who is exempt from the 24-hour limit, so the sum and the ceiling agree.
        /// </summary>
        HoldsFullAccess,
    }

    private static readonly Dictionary<string, (Reads Class, string Reason)> Pinned = new()
    {
        ["src/API/Nocturne.API/Attributes/RequireDeclaredWriteScopeAttribute.cs"] = (Reads.AccessCheck, "gates a write on the caller's scopes"),
        ["src/API/Nocturne.API/Attributes/RequireScopeAttribute.cs"] = (Reads.AccessCheck, "gates an action on the caller's scopes"),
        ["src/API/Nocturne.API/Authorization/ActivityReadScopeGuard.cs"] = (Reads.AccessCheck, "redacts activity the caller may not read"),
        ["src/API/Nocturne.API/Authorization/ConnectorStateReadScopeGuard.cs"] = (Reads.AccessCheck, "redacts connector state the caller may not read"),
        ["src/API/Nocturne.API/Authorization/LegacyStorageReadScopes.cs"] = (Reads.AccessCheck, "gates a legacy collection read"),
        ["src/API/Nocturne.API/Authorization/ProfileSwitchWriteScopeGuard.cs"] = (Reads.AccessCheck, "gates a write of a profile switch"),
        ["src/API/Nocturne.API/Authorization/PushTargetReadGuard.cs"] = (Reads.AccessCheck, "redacts the phone of remote commands"),
        ["src/API/Nocturne.API/Authorization/SleepBodyFigures.cs"] = (Reads.AccessCheck, "redacts the body figures of a sleep session"),
        ["src/API/Nocturne.API/Controllers/Authentication/DirectGrantController.cs"] = (Reads.OwnCredential, "Create bounds the caller's own token; Keep reads the ceiling"),
        ["src/API/Nocturne.API/Controllers/Authentication/OAuthController.cs"] = (Reads.OwnCredential, "consent, device approval and an app grant's edit bound the caller's own app"),
        ["src/API/Nocturne.API/Controllers/V1/ActivityController.cs"] = (Reads.AccessCheck, "redacts activity the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V1/AuthenticationController.cs"] = (Reads.AccessCheck, "reports what the caller's credential may do"),
        ["src/API/Nocturne.API/Controllers/V1/NotificationsController.cs"] = (Reads.AccessCheck, "shows the admin notices to a caller with full access and only their count to any other"),
        ["src/API/Nocturne.API/Controllers/V2/DDataController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/ActogramController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/CgmComparisonController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/ChartDataController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/CorrelationController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/CurrentTherapyStateController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/ErroneousReadingsController.cs"] = (Reads.AccessCheck, "builds the report from the categories the caller may read and refuses an end a clamped caller could not see"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/GlucoseGapsController.cs"] = (Reads.AccessCheck, "starts a clamped caller's window where the clamp does"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/CustomReportsController.cs"] = (Reads.AccessCheck, "limits the caller's reads and report edits"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/ExerciseAdjustmentsController.cs"] = (Reads.AccessCheck, "refuses the exercise choice to a history-clamped credential"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/GoalsController.cs"] = (Reads.AccessCheck, "withholds goal progress the caller may not read and decides whether they set or propose"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/LoopAnalysisController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/PredictionController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/RetrospectiveController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/SensorIntegrityController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/StateSpansController.cs"] = (Reads.AccessCheck, "gates span reads and writes by category"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/StatisticsController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/SummaryController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Analytics/TreatmentLogController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/ClientDevices/ClientDevicesController.cs"] = (Reads.OwnCredential, "registers the caller's own device"),
        ["src/API/Nocturne.API/Controllers/V4/Connectors/CareLinkConnectController.cs"] = (Reads.AccessCheck, "gates the sign-in on who may set up data sources"),
        ["src/API/Nocturne.API/Controllers/V4/Devices/DeviceEventController.cs"] = (Reads.AccessCheck, "gives a clamped caller no change intervals"),
        ["src/API/Nocturne.API/Controllers/V4/Devices/SitePlacementController.cs"] = (Reads.AccessCheck, "leaves the source of a site out for a clamped caller"),
        ["src/API/Nocturne.API/Controllers/V4/Devices/SiteRotationController.cs"] = (Reads.AccessCheck, "gives a clamped caller only the zones in use"),
        ["src/API/Nocturne.API/Controllers/V4/Health/ActivityController.cs"] = (Reads.AccessCheck, "redacts activity the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Health/Oura/OuraController.cs"] = (Reads.AccessCheck, "refuses an import the clamped caller could not read back"),
        ["src/API/Nocturne.API/Controllers/V4/Identity/MyPermissionsController.cs"] = (Reads.AccessCheck, "reports the caller's own scopes and 24-hour limit"),
        ["src/API/Nocturne.API/Controllers/V4/Identity/RealtimeAdmissionController.cs"] = (Reads.AccessCheck, "reports what the caller's own credential may write over a classic socket"),
        ["src/API/Nocturne.API/Controllers/V4/Identity/SetupAlertsController.cs"] = (Reads.LivesWithSum, "stamps the caller's own alert channels with their end"),
        ["src/API/Nocturne.API/Controllers/V4/Identity/TeamsController.cs"] = (Reads.ApproverCredential, "TeamRepository judges the approval by the chosen site's direct reason"),
        ["src/API/Nocturne.API/Controllers/V4/Monitoring/AlertReplayController.cs"] = (Reads.AccessCheck, "redacts and clamps the caller's replay"),
        ["src/API/Nocturne.API/Controllers/V4/Monitoring/AlertRulesController.cs"] = (Reads.LivesWithSum, "stamps the caller's own alert channels with their end; the overlap check reads the profile only for a caller who may"),
        ["src/API/Nocturne.API/Controllers/V4/Monitoring/AlertsController.cs"] = (Reads.AccessCheck, "redacts what met an alert for a caller who may not read it"),
        ["src/API/Nocturne.API/Controllers/V4/Monitoring/NotificationsController.cs"] = (Reads.AccessCheck, "serves the kinds of notification the caller may read"),
        ["src/API/Nocturne.API/Controllers/V4/Monitoring/TenantAlertSettingsController.cs"] = (Reads.LivesWithSum, "stamps the fallback channels the caller adds with their end"),
        ["src/API/Nocturne.API/Controllers/V4/Platform/ServicesController.cs"] = (Reads.LivesWithSum, "a saved secret stops with the credential maker's end; who may adopt one reads the ceiling; the latest records leave out what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Profiles/AidConfigurationsController.cs"] = (Reads.AccessCheck, "does not call the history a clamped caller may not read unknown"),
        ["src/API/Nocturne.API/Controllers/V4/Profiles/ProfileHistoryController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Profiles/UISettingsController.cs"] = (Reads.AccessCheck, "gates a settings section on its read scope"),
        ["src/API/Nocturne.API/Controllers/V4/Realtime/LegacySocketController.cs"] = (Reads.AccessCheck, "gates a classic socket's write on the caller's own scopes"),
        ["src/API/Nocturne.API/Controllers/V4/TenantAdmin/MigrationController.cs"] = (Reads.AccessCheck, "refuses an import the clamped caller could not read back"),
        ["src/API/Nocturne.API/Controllers/V4/TenantAdmin/RejectedUploadsController.cs"] = (Reads.AccessCheck, "refuses a clamped caller a history read"),
        ["src/API/Nocturne.API/Controllers/V4/Treatments/FoodsController.cs"] = (Reads.AccessCheck, "gates a delete that removes attributions"),
        ["src/API/Nocturne.API/Controllers/V4/Treatments/NutritionController.cs"] = (Reads.AccessCheck, "redacts what the caller may not read"),
        ["src/API/Nocturne.API/Controllers/V4/Wrapped/WrappedController.cs"] = (Reads.AccessCheck, "reads the sources the caller may read and refuses a clamped caller the year"),
        ["src/API/Nocturne.API/Extensions/CallerUnderLocks.cs"] = (Reads.Accessor, "narrows the sum and the ceiling to what the caller holds under the locks of a change"),
        ["src/API/Nocturne.API/Extensions/HttpContextExtensions.cs"] = (Reads.Accessor, "defines the readers and the ceiling's fallback"),
        ["src/API/Nocturne.API/Filters/HistoryClampHeaderAttribute.cs"] = (Reads.AccessCheck, "marks a response to the clamped caller"),
        ["src/API/Nocturne.API/Hubs/HubAuthorization.cs"] = (Reads.AccessCheck, "carries the connection's scopes to its hub checks"),
        ["src/API/Nocturne.API/Middleware/MemberScopeMiddleware.cs"] = (Reads.Accessor, "resolves the sum and the ceiling from the same credential"),
        ["src/API/Nocturne.API/Reports/ReportCatalogue.cs"] = (Reads.AccessCheck, "offers the reports the caller may read"),
        ["src/API/Nocturne.API/Reports/ReportRenderer.cs"] = (Reads.AccessCheck, "redacts and clamps the caller's report"),
        ["src/API/Nocturne.API/Services/Devices/PatientDeviceHistory.cs"] = (Reads.AccessCheck, "leaves a device whose older records a clamped writer cannot read to the job"),
        ["src/API/Nocturne.API/Services/Identity/AuthorizationService.cs"] = (Reads.HoldsFullAccess, "limits a device subject's token as its [RequireSuperuser] maker reads"),
        ["src/API/Nocturne.API/Services/ProfileActivations/ProfileActivationWriter.cs"] = (Reads.AccessCheck, "settles a clamped caller's change past the clamp, who is answered none of it"),
        ["src/API/Nocturne.API/Services/Realtime/ServedDocuments.cs"] = (Reads.AccessCheck, "sends clients who are not clamped, and upstream, what a clamped caller's write left stored"),
        ["src/API/Nocturne.API/Services/Treatments/ServedRowChanges.cs"] = (Reads.AccessCheck, "reads what other clients hold past the clamp only for a clamped caller, who is answered none of it"),
        ["src/API/Nocturne.API/Services/Treatments/TreatmentService.cs"] = (Reads.AccessCheck, "looks a re-sent meal up past the clamp only for a clamped caller"),
        ["src/API/Nocturne.API/Services/Platform/StatusService.cs"] = (Reads.AccessCheck, "reports only what the caller may read"),
    };

    /// <summary>
    /// The sites that give someone else access, whole files or <c>file: Type.Member</c>. Each reads
    /// <c>CallerGrantCeiling</c> and none of the sum readers.
    /// </summary>
    private static readonly string[] GivesToOthers =
    [
        "src/API/Nocturne.API/Controllers/V4/Identity/GuestLinkController.cs",
        "src/API/Nocturne.API/Controllers/V4/Identity/MemberInviteController.cs",
        "src/API/Nocturne.API/Controllers/V4/Identity/MemberRecoveryController.cs",
        "src/API/Nocturne.API/Controllers/V4/Identity/MembershipRequestController.cs",
        "src/API/Nocturne.API/Controllers/V4/Identity/RoleController.cs",
        "src/API/Nocturne.API/Controllers/V4/Identity/ShareLinkController.cs",
        "src/API/Nocturne.API/Controllers/V4/PlatformAdmin/AccessRequestController.cs",
        // A public year-in-review link gives a snapshot of the caller's story to anyone.
        "src/API/Nocturne.API/Controllers/V4/Wrapped/WrappedLinksController.cs",
        "src/API/Nocturne.API/Controllers/Authentication/DirectGrantController.cs: DirectGrantController.Keep",
        "src/API/Nocturne.API/Controllers/V4/Connectors/ConfigurationController.cs: ConfigurationController.SaveSecrets",
        "src/API/Nocturne.API/Controllers/V4/Platform/ServicesController.cs: ServicesController.GetConnections",
        $"{Extensions}: HttpContextExtensions.OutlastsCallerAccess",
        $"{Extensions}: HttpContextExtensions.MemberOutlastsCallerRefusal",
        $"{Extensions}: HttpContextExtensions.InheritAccessEnd",
        $"{Extensions}: HttpContextExtensions.InheritGivenHistoryClamp",
        $"{Extensions}: HttpContextExtensions.PublicSharingEndDateRefusal",
        $"{Extensions}: HttpContextExtensions.SharingRefusal",
        $"{Extensions}: HttpContextExtensions.MayKeepDeviceCredentials",
    ];

    private const string Extensions = "src/API/Nocturne.API/Extensions/HttpContextExtensions.cs";

    /// <summary>
    /// The members of a giving site that read the sum through an alias to decide what the caller may
    /// do or see, not what they give, each with why.
    /// </summary>
    private static readonly Dictionary<string, string> AccessChecksInGivingSites = new()
    {
        ["src/API/Nocturne.API/Controllers/V4/Identity/MemberInviteController.cs: MemberInviteController.GetMembers"] =
            "whether the member list shows a manager's detail; what may be given reads the ceiling",
        ["src/API/Nocturne.API/Controllers/V4/Identity/RoleController.cs: RoleController.GetRoles"] =
            "whether the list shows every role to a role manager or the assignable ones; CanGrant reads the ceiling",
    };

    private static readonly Lazy<MemberUses> Calls = new(() => RepoCompilation.ScanSrc(InTheApi(SumReads)));

    private static readonly Lazy<MemberUses> AliasCalls = new(() => RepoCompilation.ScanSrc(InTheApi(AliasReads)));

    [Fact]
    public void EveryNameTheGuardReadsIsBound()
    {
        Calls.Value.Unbound.Should().BeEmpty("a name the scan cannot bind may read the sum");
        AliasCalls.Value.Unbound.Should().BeEmpty("a name the scan cannot bind may read the sum");
    }

    [Fact]
    public void EveryFileThatReadsTheSumIsPinned()
    {
        Sites(Calls).Select(c => c.File).Distinct().Except(Pinned.Keys).Should().BeEmpty(
            "a file that reads the sum is pinned here with its class and why; one that gives to others reads CallerGrantCeiling");
    }

    [Fact]
    public void EveryPinnedFileStillReadsTheSum()
    {
        Pinned.Keys.Except(Sites(Calls).Select(c => c.File)).Should().BeEmpty("a stale entry would silently cover a future call");
    }

    [Fact]
    public void NoSiteThatGivesToOthersReadsTheSum()
    {
        Sites(Calls).Where(c => GivesToOthers.Any(site => Covers(site, c)))
            .Select(c => $"{c.File}: {c.Member}")
            .Should().BeEmpty("what a member gives anyone else is bounded by CallerGrantCeiling, not the sum");
    }

    [Fact]
    public void NoSiteThatGivesToOthersReadsTheSumThroughAnAlias()
    {
        Sites(AliasCalls).Where(c => GivesToOthers.Any(site => Covers(site, c)))
            .Select(c => $"{c.File}: {c.Member}")
            .Except(AccessChecksInGivingSites.Keys)
            .Should().BeEmpty("HasScope, HasPermission, IsSuperuser, AuthContext.Scopes and RequestMembership.Of read the sum too");
    }

    [Fact]
    public void EveryAccessCheckInAGivingSiteStillReadsAnAlias()
    {
        AccessChecksInGivingSites.Keys.Except(Sites(AliasCalls).Select(c => $"{c.File}: {c.Member}"))
            .Should().BeEmpty("a stale entry would silently cover a future call");
    }

    [Fact]
    public void EverySiteThatGivesToOthersStillExists()
    {
        foreach (var site in GivesToOthers)
        {
            var (file, member) = Split(site);
            var source = RepoSources.Under("src/API").SingleOrDefault(s => s.Path == file);
            source.Should().NotBeNull($"{file} is listed as giving to others");
            if (member is null)
                continue;

            source!.Tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Select(method => EnclosingMember.Of(method.ParameterList)).Should().Contain(member);
        }
    }

    [Fact]
    public void NoFileIsPinnedAndListedAsAWholeGivingSite()
    {
        Pinned.Keys.Intersect(GivesToOthers).Should().BeEmpty();
    }

    private static bool Covers(string site, (string File, string Member) call) =>
        Split(site) is var (file, member) && file == call.File && (member is null || member == call.Member);

    private static (string File, string? Member) Split(string site) =>
        site.Split(": ", 2) is [var file, var member] ? (file, member) : (site, null);

    private const string Usings = """
        global using Nocturne.API.Extensions;
        global using Nocturne.API.Middleware;
        global using Nocturne.Core.Contracts.Multitenancy;
        global using Nocturne.Core.Models.Authorization;
        global using Aliased = Nocturne.API.Middleware.RequestMembership;
        """;

    [Theory]
    [InlineData("class C { object M(HttpContext c) => c.GetGrantedScopes(); }", true)]
    [InlineData("class C { object M(HttpContext c) => HttpContextExtensions.GetGrantedScopes(c); }", true)]
    [InlineData("using static Nocturne.API.Extensions.HttpContextExtensions;\nclass C { object M(HttpContext c) => c.IsCallerHistoryClamped(); }", true)]
    [InlineData("using X = Nocturne.API.Extensions.HttpContextExtensions;\nclass C { object? M(HttpContext c) => X.CallerAccessEndsAt(c); }", true)]
    [InlineData("class C { Func<object> M(HttpContext c) => c.GetGrantedScopes; }", true)]
    [InlineData("class C { bool M(ICategoryReadContext c) => c.IsHistoryClamped; }", true)]
    [InlineData("class C { bool M(ICategoryReadContext c) => c is { IsHistoryClamped: true }; }", true)]
    [InlineData("class C { bool M() => MemberScopeResolver.IsHistoryClamped(false, false, []); }", false)]
    [InlineData("class Dto { public DateTime? CallerAccessEndsAt; } class C { object? M(Dto d) => d.CallerAccessEndsAt; }", false)]
    [InlineData("class C { object? M(HttpContext c) => c.CallerGrantCeiling(); }", false)]
    public void SeesAReadOfTheSum(string source, bool expected) => Finds(SumReads, source, expected);

    [Theory]
    [InlineData("class C { bool M(HttpContext c) => c.HasScope(\"x\"); }", true)]
    [InlineData("using static Nocturne.API.Extensions.HttpContextExtensions;\nclass C { bool M(HttpContext c) => c.IsSuperuser(); }", true)]
    [InlineData("class C { bool M(HttpContext c) => c.GetAuthContext()!.HasPermission(\"x\"); }", true)]
    [InlineData("class C { object? M(HttpContext c) => c.GetAuthContext()?.Scopes; }", true)]
    [InlineData("class C { object? M(HttpContext c) { var auth = c.GetAuthContext(); return auth?.Scopes; } }", true)]
    [InlineData("class C { object? M(AuthContext auth) => auth.Scopes; }", true)]
    [InlineData("class C { object? M(AuthContext auth) => auth is { Scopes: var held } ? held : null; }", true)]
    [InlineData("class C { object? M(HttpContext c) => RequestMembership.Of(c); }", true)]
    [InlineData("using R = Nocturne.API.Middleware.RequestMembership;\nclass C { object? M(HttpContext c) => R.Of(c); }", true)]
    [InlineData("class Row { public string[]? Scopes; public static object Of(object o) => o; } class C { object? M(Row r) => Row.Of(r.Scopes!); }", false)]
    [InlineData("class Row { public bool HasScope(string s) => true; } class C { bool M(Row r) => r.HasScope(\"x\"); }", false)]
    [InlineData("class C { object? M(HttpContext c) => Request\\u004dembership.Of(c); }", true)]
    [InlineData("class C { object? M(HttpContext c) => Aliased.Of(c); }", true)]
    public void SeesAReadOfTheSumThroughAnAlias(string source, bool expected) => Finds(AliasReads, source, expected);

    [Fact]
    public void SeesAReadOfTheSumThroughAGlobalStaticImport()
    {
        var file = new SourceFile("src/API/X.cs", "class C { object? M(HttpContext c) => Of(c); }");

        AliasReads(RepoCompilation.BesideTheApi(file, "global using static Nocturne.API.Middleware.RequestMembership;"), file)
            .Members.Should().Equal("src/API/X.cs: C.M");
    }

    [Fact]
    public void ANameTheScanCannotBindIsReported() =>
        FoundIn(SumReads, "class C { object M(Missing m) => m.GetGrantedScopes(); }").Unbound.Should().ContainSingle();

    private static void Finds(Func<CSharpCompilation, SourceFile, MemberUses> find, string source, bool expected)
    {
        var found = FoundIn(find, source);

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected ? ["src/API/X.cs: C.M"] : []);
    }

    private static MemberUses FoundIn(Func<CSharpCompilation, SourceFile, MemberUses> find, string source)
    {
        var file = new SourceFile("src/API/X.cs", source);
        return find(RepoCompilation.BesideTheApi(file, Usings), file);
    }

    private static Func<CSharpCompilation, SourceFile, MemberUses> InTheApi(Func<CSharpCompilation, SourceFile, MemberUses> find) =>
        (compilation, source) => source.Path.StartsWith("src/API/", StringComparison.Ordinal) ? find(compilation, source) : MemberUses.None;

    private static IEnumerable<(string File, string Member)> Sites(Lazy<MemberUses> uses) =>
        uses.Value.Members.Select(use => use.Split(": ", 2)).Select(parts => (parts[0], parts[1]));

    private static MemberUses SumReads(CSharpCompilation compilation, SourceFile source) => compilation.MembersUsing(
        source,
        [.. SumReaders, SumProperty],
        symbol => SumReaders.Any(reader => symbol.IsMember(typeof(HttpContextExtensions), reader))
            || symbol.IsMemberOrImplementation(typeof(ICategoryReadContext), SumProperty));

    private static MemberUses AliasReads(CSharpCompilation compilation, SourceFile source) => MemberUses.Of(
    [
        compilation.MembersUsing(
            source,
            [.. SumAliases, nameof(AuthContext.Scopes)],
            symbol => SumAliases.Any(alias => symbol.IsMember(typeof(HttpContextExtensions), alias) || symbol.IsMember(typeof(AuthContext), alias))
                || symbol.IsMember(typeof(AuthContext), nameof(AuthContext.Scopes))),
        compilation.MembersUsing(
            source,
            [nameof(RequestMembership.Of)],
            symbol => symbol.IsMember(typeof(RequestMembership), nameof(RequestMembership.Of))),
    ]);
}
