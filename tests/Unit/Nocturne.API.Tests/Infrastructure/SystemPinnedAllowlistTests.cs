using Microsoft.CodeAnalysis;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <see cref="INocturneDbContextFactory.CreateSystemPinnedAsync"/> reads as no reader, past every
/// share and history narrowing, so it is limited to the members listed here; its remarks give the
/// reason. The <see cref="ISubjectRepository"/> and <see cref="ITenantMembershipRepository"/> reads
/// that take the pin inside Infrastructure are limited the same way in the host, so a new caller
/// of any of them gets a cross-tenant, share-blind read only by adding itself here. An entry names the file and the member the call
/// sits in, so a new action in an allowlisted file is not covered by its neighbour. A new caller
/// is added here deliberately or not at all.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class SystemPinnedAllowlistTests
{
    private const string Method = nameof(INocturneDbContextFactory.CreateSystemPinnedAsync);

    /// <summary>The repository reads that pin the system inside Infrastructure.</summary>
    private static readonly string[] SystemPinnedReads =
    [
        nameof(ISubjectRepository.AnyPendingAccessRequestNamedAsync),
        nameof(ISubjectRepository.TenantHasCredentialedMemberAsync),
        nameof(ITenantMembershipRepository.ReadSetupGateAsync),
        nameof(ITenantMembershipRepository.CountMembersAsync),
        nameof(ITenantMembershipRepository.ListOrphanedMembersAsync),
    ];

    private static readonly string[] Allowed =
    [
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SubjectRepository.cs: SubjectRepository.AnyPendingAccessRequestNamedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SubjectRepository.cs: SubjectRepository.TenantHasCredentialedMemberAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TenantMembershipRepository.cs: TenantMembershipRepository.ReadSetupGateAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TenantMembershipRepository.cs: TenantMembershipRepository.CountMembersAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TenantMembershipRepository.cs: TenantMembershipRepository.ListOrphanedMembersAsync",
        // The public year-in-review read: the request has no tenant, share or caller, and reads one published
        // snapshot and its images by the link id its token's route names.
        "src/API/Nocturne.API/Services/Wrapped/WrappedPublicReader.cs: WrappedPublicReader.OpenLinkContextAsync",
    ];

    /// <summary>
    /// The members outside the module that call a <see cref="SystemPinnedReads"/> read: the anonymous auth
    /// status a share host's login page asks, the setup state asked on public-share requests, the
    /// setup gate every API request passes through, and the dev-only recovery-mode trigger reporting
    /// what that gate reads, and the anonymous access-request step that asks whether a name is
    /// already pending on the host's tenant. <c>IInstanceSetupState.TenantHasCredentialedMemberAsync</c>
    /// is the facade over the same pinned read, so it pins its callers too.
    /// </summary>
    private static readonly string[] AllowedReadCallers =
    [
        "src/API/Nocturne.API/Controllers/Authentication/PasskeyController.cs: PasskeyController.AccessRequestOptions",
        "src/API/Nocturne.API/Controllers/Authentication/PasskeyController.cs: PasskeyController.GetAuthStatus",
        "src/API/Nocturne.API/Controllers/V4/SetupController.cs: SetupController.GetSoleTenantWithoutOwnerAsync",
        "src/API/Nocturne.API/Services/Identity/InstanceSetupState.cs: InstanceSetupState.IsSetupCompleteAsync",
        "src/API/Nocturne.API/Services/Identity/InstanceSetupState.cs: InstanceSetupState.TenantHasCredentialedMemberAsync",
        "src/API/Nocturne.API/Middleware/TenantSetupMiddleware.cs: TenantSetupMiddleware.EvaluateGateAsync",
        "src/API/Nocturne.API/Controllers/V4/DevOnly/DevAdminController.cs: DevAdminController.EnterRecoveryMode",
    ];

    private static readonly AllowlistFence Callers = new(
        $"{Method} bypasses share and history narrowing", Allowed, AllowlistFence.Using(typeof(INocturneDbContextFactory), Method));

    /// <summary>Where the pinned reads live; every other tree is a caller.</summary>
    private const string Module = "src/Infrastructure/Nocturne.Infrastructure.Data/";

    private static readonly AllowlistFence ReadCallers = new(
        "the repository's system-pinned reads bypass share narrowing",
        AllowedReadCallers,
        (compilation, source) => source.Path.StartsWith(Module, StringComparison.Ordinal)
            ? MemberUses.None
            : compilation.MembersUsing(source, SystemPinnedReads, IsPinnedRead));

    private static bool IsPinnedRead(ISymbol symbol) =>
        SystemPinnedReads.Any(read => symbol.IsMemberOrImplementation(typeof(ISubjectRepository), read)
            || symbol.IsMemberOrImplementation(typeof(ITenantMembershipRepository), read))
        || symbol.IsMemberOrImplementation(typeof(IInstanceSetupState), nameof(IInstanceSetupState.TenantHasCredentialedMemberAsync));

    [Fact]
    public void OnlyTheAllowlistCallsTheSystemPin() => Callers.ShouldAdmitOnlyTheListed();

    [Fact]
    public void EveryAllowlistEntryStillCallsIt() => Callers.ShouldHaveNoStaleEntry();

    [Fact]
    public void OnlyTheAllowlistedHostMembersCallTheSystemPinnedReads() => ReadCallers.ShouldAdmitOnlyTheListed();

    [Fact]
    public void EveryAllowlistedHostMemberStillCallsAPinnedRead() => ReadCallers.ShouldHaveNoStaleEntry();

    [Fact]
    public void AnUnlistedCallerOfAPinnedReadIsReported()
    {
        var unlisted = new SourceFile(
            "src/API/Nocturne.API/Controllers/V4/Elsewhere.cs",
            "class Elsewhere { async Task<bool> M(ISubjectRepository s, Guid t) => await s.TenantHasCredentialedMemberAsync(t, default); }");

        ReadCallers.Unlisted(unlisted, Support).Should().Equal("src/API/Nocturne.API/Controllers/V4/Elsewhere.cs: Elsewhere.M");
    }

    [Theory]
    [InlineData("class C { async Task M(INocturneDbContextFactory f) => await f.CreateSystemPinnedAsync(default); }", "C.M")]
    [InlineData("class C { object? M(INocturneDbContextFactory? f) => f?.CreateSystemPinnedAsync(default); }", "C.M")]
    [InlineData("class C { Func<Guid, CancellationToken, ValueTask<NocturneDbContext>> M(INocturneDbContextFactory f) => f.CreateSystemPinnedAsync; }", "C.M")]
    [InlineData("class C { void M(NocturneDbContextFactory f) { async Task Local() => await f.CreateSystemPinnedAsync(default); } }", "C.M")]
    [InlineData("class C { C(INocturneDbContextFactory f) => f.CreateSystemPinnedAsync(default); }", "C.C")]
    [InlineData("class C { INocturneDbContextFactory f = null!; Task P => f.CreateSystemPinnedAsync(default).AsTask(); }", "C.P")]
    [InlineData("class C { static INocturneDbContextFactory f = null!; Func<Task> F = () => f.CreateSystemPinnedAsync(default).AsTask(); }", "C.F")]
    [InlineData("class O { class C { void M(INocturneDbContextFactory f) => f.CreateSystemPinnedAsync(default); } }", "O.C.M")]
    [InlineData("using F = Nocturne.Infrastructure.Data.Services.INocturneDbContextFactory;\nclass C { void M(F f) => f.CreateSystemPinnedAsync(default); }", "C.M")]
    [InlineData("class C { async Task M(INocturneDbContextFactory f) => await f.CreateForTenantAsync(default); }", null)]
    [InlineData("class Other { public void CreateSystemPinnedAsync() { } } class C { void M(Other o) => o.CreateSystemPinnedAsync(); }", null)]
    public void FindsTheCallingMember(string source, string? expected) => Finds(Callers, source, expected);

    [Theory]
    [InlineData("class C { object M(ITenantMembershipRepository m) => m.ReadSetupGateAsync(default); }", "C.M")]
    [InlineData("class C { object? M(ISubjectRepository? s) => s?.TenantHasCredentialedMemberAsync(default, default); }", "C.M")]
    [InlineData("class C { Func<Guid, CancellationToken, Task<bool>> M(ISubjectRepository s) => s.TenantHasCredentialedMemberAsync; }", "C.M")]
    [InlineData("class C { object M(Nocturne.Infrastructure.Data.Repositories.SubjectRepository s) => s.TenantHasCredentialedMemberAsync(default, default); }", "C.M")]
    [InlineData("class C { object M(Nocturne.API.Services.Identity.IInstanceSetupState s) => s.TenantHasCredentialedMemberAsync(default, default); }", "C.M")]
    [InlineData("class C { object M(ISubjectRepository s) => s.IsPlatformAdminAsync(default, default); }", null)]
    [InlineData("class Other { public int CountMembersAsync() => 0; } class C { int M(Other o) => o.CountMembersAsync(); }", null)]
    public void FindsTheMemberCallingAPinnedRead(string source, string? expected) => Finds(ReadCallers, source, expected);

    private const string Support =
        "global using Nocturne.Core.Contracts.Auth; global using Nocturne.Core.Contracts.Multitenancy; "
        + "global using Nocturne.Infrastructure.Data; global using Nocturne.Infrastructure.Data.Services;";

    private static void Finds(AllowlistFence fence, string source, string? expected)
    {
        var found = fence.FoundIn(new SourceFile("src/X.cs", source), Support);

        found.Unbound.Should().BeEmpty();
        found.Members.Should().Equal(expected is null ? [] : [$"src/X.cs: {expected}"]);
    }
}
