using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Demo;

/// <summary>
/// Lifecycle operations for the demo: provisioning the host tenant's access grants and the demo clinic beside it,
/// resetting the clinic persona's views, and resetting the whole demo back to a freshly provisioned state.
/// </summary>
/// <remarks>
/// The demo is a host tenant (<see cref="DemoTenantKind.Host"/>) and the demo clinic (<see cref="DemoClinic"/>): a person
/// tenant for each archetype (<see cref="DemoTenantKind.Person"/>) and a team that follows the host and each of them, whose
/// one staff member is the clinic persona. Every visitor session is on the host tenant's own address, as its demo member or, with
/// <c>as=clinic</c>, as the persona.
/// <para>
/// The host carries two access paths. The Public system subject holds every scope in
/// <see cref="Scope.PublicShareScopes"/> with no history limit, so the tenant's
/// share link shows the full history of every shareable category. Separately, one non-system
/// member holds the tenant's own <c>demo-visitor</c> role
/// (<see cref="Scope.DemoVisitorPermissions"/>, not a seed role) so an anonymous
/// visitor can be signed in as a real member (see <c>DemoSessionController</c>) and reach the
/// write and settings surfaces the read-only share host cannot serve.
/// </para>
/// <para>
/// The demo member is identified by its <em>membership</em> row
/// (<c>tenant_members.username</c>, unique per tenant), never by the subject's global
/// username: <c>subjects.username</c> carries no unique index and any operator or
/// invitee can choose one, so a global lookup could bind the demo to an unrelated
/// account and hand its session to anonymous callers. The clinic persona is found the same way, by what only the demo
/// wrote: the host's demo config names the clinic's team, and the persona is that team's demo subject on it as staff.
/// </para>
/// </remarks>
public sealed class DemoTenantService : IDemoPersonaReader
{
    /// <summary>
    /// Value of <c>tenant_members.username</c> for the demo tenant's human-facing
    /// member. Unique per tenant, so it identifies exactly one membership. Every
    /// visitor is signed in as this one member, so concurrent visitors share its
    /// view and its edits.
    /// </summary>
    public const string DemoMemberUsername = "demo";

    /// <summary>
    /// The advisory lock class a clinic provision, a reset and a visitor reset each hold per host
    /// (<see cref="ProvisionAsync"/>, <see cref="ResetAsync"/>, <see cref="ResetVisitorStateAsync"/>).
    /// </summary>
    internal const int ClinicLockClass = 0x4E44_434C;

    /// <summary>Display name of the demo member, shown in the app's account menu.</summary>
    public const string DemoMemberName = "Demo Visitor";

    /// <summary>
    /// Slug of the demo tenant's own role. Not one of the seed roles — see
    /// <see cref="EnsureDemoRoleAsync"/>.
    /// </summary>
    public const string DemoRoleSlug = "demo-visitor";

    /// <summary>
    /// Value of <c>tenant_members.username</c> for the owner of a demo clinic person's site: a demo subject named after the
    /// person, whom the person's goals name (<see cref="DemoClinicSeeds.Goals"/>). It has no passkey and no session is
    /// issued for it, so nobody signs in as it.
    /// </summary>
    public const string PersonOwnerUsername = "owner";

    /// <summary>The audit actor the seeding and the visitor reset of a person's goals write as.</summary>
    internal const string GoalSeedActor = "demo:clinic-goals";

    private readonly INocturneDbContextFactory _factory;
    private readonly ITenantRepository _tenants;
    private readonly ITenantMembershipRepository _members;
    private readonly ISubjectRepository _subjects;
    private readonly ISubjectDeletion _deletion;
    private readonly IFirstPartyTokenRepository _sessions;
    private readonly ITenantService _tenantService;
    private readonly PublicAccessCacheService _publicAccessCache;
    private readonly ITenantCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<DemoTenantService> _logger;
    private readonly IAccountLinkRoute _linkRoute;
    private readonly GrantRevocationService _grantRevocation;
    private readonly IMemoryCache _tenantRows;
    private readonly IPeopleViewRepository _views;
    private readonly IFlagRuleRepository _rules;
    private readonly IServiceScopeFactory _scopes;

    /// <param name="factory">For the units of work a reset and a provision run in.</param>
    /// <param name="tenants">Finds the demo tenant and reads its row.</param>
    /// <param name="members">Finds the demo member.</param>
    /// <param name="subjects">Checks that a retired demo member is a demo subject.</param>
    /// <param name="deletion">Deletes a retired demo member with its memberships and what it made.</param>
    /// <param name="sessions">The first-party sessions a retired demo visitor's rows are deleted from.</param>
    /// <param name="tenantService">Re-seeds the roles and the Public membership after a reset.</param>
    /// <param name="publicAccessCache">Evicted when the Public membership's grant is rewritten.</param>
    /// <param name="cache">The tenant cache a reset clears of the demo tenant's entries.</param>
    /// <param name="time">The clock that stamps onboarding, the reset and membership changes.</param>
    /// <param name="logger">Logs each reset and what provisioning or retiring the demo member found amiss.</param>
    /// <param name="linkRoute">Where an account-link sign-in is routed, for the repositories a provision opens.</param>
    /// <param name="grantRevocation">Evicts the sessions a rewrite of the demo role caps.</param>
    /// <param name="tenantRows">The cached tenant rows (<see cref="TenantCacheEviction"/>) evicted when a person tenant is made a demo tenant.</param>
    /// <param name="views">The clinic persona's saved views, seeded at provisioning.</param>
    /// <param name="rules">The clinic persona's personal flag rules, deleted at provisioning.</param>
    /// <param name="scopes">Opens the scope of a person's site that its goals are seeded in.</param>
    public DemoTenantService(
        INocturneDbContextFactory factory,
        ITenantRepository tenants,
        ITenantMembershipRepository members,
        ISubjectRepository subjects,
        ISubjectDeletion deletion,
        IFirstPartyTokenRepository sessions,
        ITenantService tenantService,
        PublicAccessCacheService publicAccessCache,
        ITenantCache cache,
        TimeProvider time,
        ILogger<DemoTenantService> logger,
        IAccountLinkRoute linkRoute,
        GrantRevocationService grantRevocation,
        IMemoryCache tenantRows,
        IPeopleViewRepository views,
        IFlagRuleRepository rules,
        IServiceScopeFactory scopes)
    {
        _factory = factory;
        _tenants = tenants;
        _members = members;
        _subjects = subjects;
        _deletion = deletion;
        _sessions = sessions;
        _tenantService = tenantService;
        _publicAccessCache = publicAccessCache;
        _cache = cache;
        _time = time;
        _logger = logger;
        _linkRoute = linkRoute;
        _grantRevocation = grantRevocation;
        _tenantRows = tenantRows;
        _views = views;
        _rules = rules;
        _scopes = scopes;
    }

    /// <summary>
    /// Returns the demo host, or <see langword="null"/> when none is provisioned.
    /// </summary>
    public Task<TenantRecord?> FindDemoTenantAsync(CancellationToken ct = default) =>
        _tenants.FindDemoTenantAsync(ct);

    /// <summary>
    /// Resolves the subject id behind the demo tenant's member membership, or
    /// <see langword="null"/> when the tenant has no demo member.
    /// </summary>
    /// <remarks>
    /// The subject must itself be flagged a demo subject, not merely hold the
    /// membership under the demo username. Both callers act on the result in ways that must never
    /// reach a real account — one issues a session for it to any anonymous caller, the other
    /// deletes it — and the membership alone does not establish that:
    /// <see cref="EnsureDemoMemberAsync"/> adopts a pre-existing row under that username rather
    /// than asserting it created it. Filtering here means the session endpoint fails closed by
    /// returning 404 rather than depending on a later guard whose refusal a caller might drop.
    /// </remarks>
    public async Task<Guid?> FindDemoMemberSubjectIdAsync(Guid tenantId, CancellationToken ct = default)
    {
        var member = await _members.FindMemberByUsernameAsync(tenantId, DemoMemberUsername, ct);
        return member is { IsDemoSubject: true } ? member.SubjectId : null;
    }

    /// <summary>
    /// Resolves the clinic persona behind the host's clinic team, or <see langword="null"/> when the clinic is not
    /// provisioned. Only ever a demo subject (<see cref="TeamRepository.FindDemoStaffAsync"/>), for the reason
    /// <see cref="FindDemoMemberSubjectIdAsync"/> gives.
    /// </summary>
    public async Task<Guid?> FindClinicPersonaAsync(TenantRecord host, CancellationToken ct = default)
    {
        if (host.DemoConfig?.ClinicTeamId is not { } teamId)
            return null;

        await using var db = await _factory.CreatePlatformAsync(ct);
        return await TeamRepository.FindDemoStaffAsync(db, teamId, ct);
    }

    /// <summary>
    /// Whether <paramref name="subjectId"/> is the subject <see cref="FindClinicPersonaAsync"/> names on the demo host.
    /// </summary>
    public async Task<bool> IsClinicPersonaAsync(Guid subjectId, CancellationToken ct = default) =>
        await FindDemoTenantAsync(ct) is { } host && await FindClinicPersonaAsync(host, ct) == subjectId;

    /// <summary>
    /// Provisions the demo on the host <paramref name="hostId"/>: its access (<see cref="ConfigureAccessAsync"/>), then
    /// the demo clinic beside it, a person tenant for each archetype with its owner, the clinic's team following the host
    /// and each person, the persona as its staff, the team's seeded flag rules, the persona's seeded views and each
    /// person's seeded goals (<see cref="DemoClinicSeeds"/>). Adds only what is missing, so a second call writes nothing
    /// and a call after a failed one or a failed reset repairs what they left. The team's rules are brought into line with the seeds, and
    /// any personal rule the persona holds is deleted.
    /// </summary>
    /// <remarks>
    /// A person's slug held by a tenant that is not a demo person is never adopted: that person is left out and logged.
    /// The persona joins as staff, never as a manager, and holds no membership but what the team's access gives at the
    /// demo's own tenants.
    /// <para>
    /// Holds the host's <see cref="ClinicLockClass"/> lock throughout. Two first provisions would otherwise each find no
    /// team, so each would make a team and a persona of its own, and the loser's would keep their access for good; two
    /// would also each seed the persona's views. A provision beside a reset would write to
    /// tenants the reset has deleted.
    /// </para>
    /// </remarks>
    public async Task ProvisionAsync(Guid hostId, CancellationToken ct = default)
    {
        await using var guard = await _factory.CreatePlatformAsync(ct);
        await guard.HoldWhileAsync(ClinicLockClass, hostId, token => ProvisionHeldAsync(hostId, token), ct);
    }

    private async Task ProvisionHeldAsync(Guid hostId, CancellationToken ct)
    {
        if (!IsLiveDemo(await _tenants.GetAsync(hostId, ct)))
            return;

        await ConfigureAccessAsync(hostId, ct);
        if (await _tenants.GetAsync(hostId, ct) is { } host)
            await ProvisionClinicHeldAsync(host, ct);
    }

    private async Task ProvisionClinicHeldAsync(TenantRecord host, CancellationToken ct)
    {
        var people = await EnsurePeopleAsync(host, ct);
        IReadOnlyList<TeamProvisionSite> sites =
        [
            new(host.Id, RoleSeeds.Clinician, LimitTo24Hours: false, DemoClinic.HostGroups),
            .. people.Select(p => new TeamProvisionSite(p.Tenant.Id, RoleSeeds.Clinician, p.Person.LimitTo24Hours, p.Person.Groups)),
        ];

        var personaId = await TeamReasonWrites.RunAsync<Guid>(
            "demo clinic provision",
            token => DbUnitOfWork.OpenPlatformAsync(_factory, token),
            async (unit, token) =>
            {
                var tenants = new TenantRepository(unit);
                var clinicTeamId = (await tenants.GetAsync(host.Id, token))?.DemoConfig?.ClinicTeamId;
                var persona = clinicTeamId is { } existing
                    ? await TeamRepository.FindDemoStaffAsync(unit.Context, existing, token)
                    : null;
                if (persona is null)
                {
                    // Anyone can obtain a session for the persona, so it is a demo subject, as the demo member is.
                    persona = await new SubjectRepository(unit, _linkRoute, _time)
                        .CreateAsync(new NewSubject(DemoClinic.PersonaName, IsDemoSubject: true), token);
                    await unit.Context.SaveChangesAsync(token);
                }

                var (provisioned, changes) = await TeamRepository.LockProvisionAsync(
                    unit,
                    new TeamProvision(clinicTeamId, DemoClinic.TeamName, DemoClinic.Groups, persona.Value, sites),
                    _time.GetUtcNow().UtcDateTime,
                    token);
                if (provisioned != clinicTeamId)
                {
                    await tenants.UpdateAsync(host.Id, new TenantEdit(DemoConfig: new DemoConfigEdit(ClinicTeamId: provisioned)), token);
                    await unit.Context.SaveChangesAsync(token);
                }

                await FlagRuleRepository.LockProvisionedRulesAsync(unit, provisioned, DemoClinicSeeds.TeamRules, token);
                return (persona.Value, changes);
            },
            _grantRevocation,
            _time.GetUtcNow().UtcDateTime,
            ct);

        await DemoClinicSeeds.SeedAsync(_views, _rules, personaId, ct);

        foreach (var (tenant, person) in people)
        {
            await OnItsOwnAsync(person, async () =>
            {
                if (await EnsurePersonOwnerAsync(tenant.Id, person, ct) is { } ownerId)
                {
                    await WriteGoalsAsync(
                        tenant,
                        (goals, now) => DemoClinicSeeds.SeedGoalsAsync(goals, person.Key, ownerId, personaId, now, _logger, ct));
                }
            }, ct);
        }
    }

    /// <summary>
    /// Runs <paramref name="write"/>, a write of the goals of <paramref name="person"/>, and logs its failure rather than
    /// throw it, so the people after them are still written. The next provision or visitor reset writes what it left.
    /// </summary>
    private async Task OnItsOwnAsync(DemoClinicPerson person, Func<Task> write, CancellationToken ct)
    {
        try
        {
            await write();
        }
        catch (Exception ex) when (Nocturne.Core.Models.CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogError(
                ex, "Writing the goals of demo clinic person {Person} failed; the other people are still written", person.DisplayName);
        }
    }

    /// <summary>
    /// The owner of the person's site (<see cref="PersonOwnerUsername"/>), made with its demo subject when the site has
    /// none; null, and logged, when a subject that is not a demo subject holds that membership or the site has no owner
    /// role, so its goals are left unseeded.
    /// </summary>
    private async Task<Guid?> EnsurePersonOwnerAsync(Guid tenantId, DemoClinicPerson person, CancellationToken ct)
    {
        if (await _members.FindMemberByUsernameAsync(tenantId, PersonOwnerUsername, ct) is { } member)
        {
            if (member.IsDemoSubject)
                return member.SubjectId;

            _logger.LogWarning(
                "The owner membership of demo clinic person {Person} is held by a subject that is not a demo subject; leaving their goals unseeded",
                person.DisplayName);
            return null;
        }

        await using var unit = await DbUnitOfWork.OpenForTenantAsync(_factory, tenantId, ct);
        var members = new TenantMembershipRepository(unit, _linkRoute);
        var subjects = new SubjectRepository(unit, _linkRoute, _time);

        return await unit.CommitAsync<Guid?>(async t =>
        {
            if (await members.FindRoleIdBySlugAsync(tenantId, RoleSeeds.Owner, t) is not { } ownerRoleId)
            {
                _logger.LogWarning(
                    "The site of demo clinic person {Person} has no owner role; leaving their goals unseeded", person.DisplayName);
                return null;
            }

            // A demo subject, so a reset can retire it and nothing that names who can sign in counts it.
            var ownerId = await subjects.CreateAsync(new NewSubject(person.DisplayName, IsDemoSubject: true), t);
            await members.AddMemberAsync(
                new NewTenantMember(tenantId, ownerId, [ownerRoleId], Label: person.DisplayName, Username: PersonOwnerUsername)
                    { How = MembershipJoinHow.System, By = null },
                t);
            await unit.Context.SaveChangesAsync(t);
            return ownerId;
        }, ct: ct);
    }

    /// <summary>The subject behind the owner membership of a person's site, when it is a demo subject.</summary>
    private async Task<Guid?> FindPersonOwnerAsync(Guid tenantId, CancellationToken ct) =>
        await _members.FindMemberByUsernameAsync(tenantId, PersonOwnerUsername, ct) is { IsDemoSubject: true } member
            ? member.SubjectId
            : null;

    /// <summary>
    /// Runs <paramref name="write"/>, a write of the person's goals that says whether it changed any
    /// (<see cref="DemoClinicSeeds.SeedGoalsAsync"/>, <see cref="DemoClinicSeeds.ResetGoalsAsync"/>), in a scope of their
    /// site that reads as no one and writes as the system; each goal's record names the subject that set, proposed or
    /// accepted it. A write that changes goals clears the ones the People overview keeps for the site
    /// (<see cref="TenantCacheFamily.Goals"/>).
    /// </summary>
    private async Task WriteGoalsAsync(
        TenantRecord tenant, Func<IGoalRepository, DateTime, Task<bool>> write)
    {
        await using var scope = TenantJobScope.Open(
            _scopes, new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, tenant.IsActive, tenant.IsDemo), GoalSeedActor);
        // A write that throws may have changed some of the goals first.
        var wrote = true;
        try
        {
            wrote = await write(scope.ServiceProvider.GetRequiredService<IGoalRepository>(), _time.GetUtcNow().UtcDateTime);
        }
        finally
        {
            if (wrote)
            {
                // Not the caller's token, and caught, so a failed clear never hides why the write failed.
                try
                {
                    await scope.ServiceProvider.GetRequiredService<ITenantCache>()
                        .RemoveFamilyAsync(TenantCacheFamily.Goals, CancellationToken.None);
                }
                catch (Exception ex) when (Nocturne.Core.Models.CallerCancellation.IsNot(ex, CancellationToken.None))
                {
                    _logger.LogError(ex, "Clearing the cached goals of demo site {Slug} failed", tenant.Slug);
                }
            }
        }
    }

    /// <summary>
    /// The person tenant of each archetype, made when its slug is free; one whose slug a tenant other than a demo person
    /// holds is left out.
    /// </summary>
    private async Task<IReadOnlyList<(TenantRecord Tenant, DemoClinicPerson Person)>> EnsurePeopleAsync(
        TenantRecord host, CancellationToken ct)
    {
        var people = new List<(TenantRecord, DemoClinicPerson)>();
        foreach (var person in DemoClinic.People)
        {
            var slug = DemoClinic.SlugOf(host.Slug, person);
            var tenant = await _tenants.FindBySlugAsync(slug, ct);
            if (tenant is null)
            {
                var created = await _tenantService.CreateWithoutOwnerAsync(slug, person.DisplayName, ct);
                var createdTenant = (await _tenants.GetAsync(created.Id, ct))!;
                // The resolved tenant context carries IsDemo, which lets a site with no owner past setup.
                await TenantRowWrites.EditAsync(
                    _factory,
                    _tenantRows,
                    created.Id,
                    TenantDefaults(createdTenant) with
                    {
                        AllowPublicDocs = null,
                        IsDemo = true,
                        DemoConfig = new DemoConfigEdit(Kind: DemoTenantKind.Person),
                    },
                    ct);
                tenant = (await _tenants.GetAsync(created.Id, ct))!;
            }
            else if (!IsDemoPerson(tenant))
            {
                _logger.LogWarning(
                    "Slug {Slug} of demo clinic person {Person} belongs to a tenant that is not a demo person; leaving that person out",
                    slug, person.DisplayName);
                continue;
            }

            await EnsureSeededAsync(tenant.Id, ct);
            people.Add((tenant, person));
        }

        return people;
    }

    /// <summary>The person tenants of the host's archetypes that exist, as <see cref="EnsurePeopleAsync"/> would adopt them.</summary>
    private async Task<IReadOnlyList<(TenantRecord Tenant, DemoClinicPerson Person)>> FindPeopleAsync(
        TenantRecord host, CancellationToken ct)
    {
        var people = new List<(TenantRecord, DemoClinicPerson)>();
        foreach (var person in DemoClinic.People)
        {
            if (await _tenants.FindBySlugAsync(DemoClinic.SlugOf(host.Slug, person), ct) is { } tenant && IsDemoPerson(tenant))
                people.Add((tenant, person));
        }

        return people;
    }

    /// <summary>
    /// Seeds the roles and the Public membership of a demo tenant a wipe left without them (<see cref="WipeAsync"/>).
    /// Every seeded tenant has a Public membership and a wiped one has none, so its absence is what calls for the seed,
    /// which adds only the roles that are missing.
    /// </summary>
    private async Task EnsureSeededAsync(Guid tenantId, CancellationToken ct)
    {
        if (await _members.FindPublicMemberAsync(tenantId, ct) is null)
            await _tenantService.SeedAfterResetAsync(tenantId, ct);
    }

    private static bool IsDemoPerson(TenantRecord tenant) => IsLiveDemo(tenant) && tenant.DemoConfig?.Kind == DemoTenantKind.Person;

    /// <summary>
    /// Whether a provision may open the tenant to visitors, and a reset may empty and replace it and retire its accounts:
    /// a demo tenant whose deletion has not begun. Emptying takes minutes, so it is asked of the row as it is now before
    /// each step.
    /// </summary>
    private static bool IsLiveDemo([NotNullWhen(true)] TenantRecord? tenant) => tenant is { IsDemo: true, DeletionStartedAt: null };

    /// <summary>
    /// Applies the demo tenant's access configuration: re-seeds what a wipe left it without
    /// (<see cref="EnsureSeededAsync"/>), marks onboarding complete so the app serves the dashboard
    /// instead of the setup wizard, opens the Public subject's share grant to every shareable
    /// category, and puts the demo member on the tenant's <c>demo-visitor</c> role. Idempotent:
    /// called on every provision and after every reset, so a reset that failed part-way is
    /// repaired by the demo service's next provision.
    /// </summary>
    internal async Task ConfigureAccessAsync(Guid tenantId, CancellationToken ct = default)
    {
        var tenant = await _tenants.GetAsync(tenantId, ct);
        if (tenant is null)
            return;

        await EnsureSeededAsync(tenantId, ct);

        if (await _members.FindRoleIdBySlugAsync(tenantId, DemoRoleSlug, ct) is { } existingRoleId)
        {
            var edited = await TeamReasonWrites.EditRoleAsync(
                _factory, _grantRevocation, tenantId, existingRoleId, DemoRoleEdit, editor: null,
                _time.GetUtcNow().UtcDateTime, ct);
            if (edited.Outcome != RoleChangeOutcome.Changed)
            {
                _logger.LogWarning(
                    "The demo role of tenant {TenantId} was not restored: the edit found {Outcome}",
                    tenantId, edited.Outcome);
            }
        }

        // One unit, pinned to the tenant: a new role, the Public grant and the demo member, with its
        // subject, land together.
        await using var unit = await DbUnitOfWork.OpenForTenantAsync(_factory, tenantId, ct);
        var members = new TenantMembershipRepository(unit, _linkRoute);
        var subjects = new SubjectRepository(unit, _linkRoute, _time);

        await unit.CommitAsync(async t =>
        {
            unit.EvictAtEnd(() => _publicAccessCache.Evict(tenantId));
            await TenantRowWrites.StageEditAsync(unit, _tenantRows, tenantId, TenantDefaults(tenant), t);

            var publicMember = await members.FindPublicMemberAsync(tenantId, t);
            var demoMember = await members.FindMemberByUsernameAsync(tenantId, DemoMemberUsername, t);
            await unit.LockMembershipsAsync(
                tenantId, new[] { publicMember, demoMember }.OfType<TenantMemberRecord>().Select(m => m.SubjectId), t);

            var demoRoleId = await EnsureDemoRoleAsync(members, tenantId, t);
            await unit.Context.SaveChangesAsync(t);

            await GrantPublicAccessAsync(members, tenantId, t);
            await EnsureDemoMemberAsync(members, subjects, tenantId, demoRoleId, t);

            await unit.Context.SaveChangesAsync(t);
        }, ct);
    }

    /// <summary>
    /// Resets the demo to a freshly provisioned state: every demo tenant, host and person, loses its data and every
    /// configuration change a visitor made (settings, roles, members, connectors, alert rules, trackers, audit history),
    /// the demo member and the clinic persona are retired with their sessions, and the clinic is provisioned afresh.
    /// </summary>
    /// <remarks>
    /// Every demo tenant is emptied first (<see cref="DrainAsync"/>), which takes long and touches no account. Then the
    /// demo member and the persona are retired, with their saved views and flag rules, and the clinic's team is
    /// removed with its groups, staff, rules and access (<see cref="RemoveClinicTeamAsync"/>), all before any tenant is
    /// wiped by <see cref="WipeAsync"/>.
    /// <para>
    /// Holds the host's <see cref="ClinicLockClass"/> lock throughout, so neither a provision nor a visitor reset runs
    /// while the host is gone or the clinic half torn down.
    /// </para>
    /// <para>
    /// Re-seeding runs after the wipes commit, as the provision's own writes (<see cref="ProvisionAsync"/>). A reset
    /// that fails or is cancelled at any step provisions the demo again before it throws, so a visitor can still open
    /// it. When that fails too, the demo service's next provision or reset repairs what it left.
    /// </para>
    /// </remarks>
    /// <returns>The reset host's id, or <see langword="null"/> when no demo host exists.</returns>
    public async Task<Guid?> ResetAsync(CancellationToken ct = default)
    {
        var host = await _tenants.FindDemoTenantAsync(ct);
        if (host is null)
            return null;

        await using var guard = await _factory.CreatePlatformAsync(ct);
        var reset = false;
        await guard.HoldWhileAsync(ClinicLockClass, host.Id, async token => reset = await ResetHeldAsync(host.Id, token), ct);
        if (!reset)
            return null;

        _logger.LogInformation("Demo {TenantId} reset: data and configuration cleared, clinic provisioned afresh", host.Id);
        return host.Id;
    }

    /// <returns>Whether the host was reset; false when it is gone or no longer a demo.</returns>
    private async Task<bool> ResetHeldAsync(Guid hostId, CancellationToken ct)
    {
        var host = await _tenants.GetAsync(hostId, ct);
        if (!IsLiveDemo(host))
            return false;

        var people = await FindPeopleAsync(host, ct);
        try
        {
            return await ReplaceAsync(host, people, ct);
        }
        catch (Exception)
        {
            await RepairAsync(host, people);
            throw;
        }
    }

    /// <summary>
    /// Provisions the demo again after a failed reset, then clears what is cached of its tenants, whose rows may be gone.
    /// Takes no token, since a caller that gave up leaves the demo without accounts as a failure does, and logs its own
    /// failures, so the reset's is the one reported.
    /// </summary>
    private async Task RepairAsync(TenantRecord host, IReadOnlyList<(TenantRecord Tenant, DemoClinicPerson Person)> people)
    {
        try
        {
            await ProvisionHeldAsync(host.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Provisioning demo {TenantId} again after a failed reset failed", host.Id);
        }

        foreach (var tenantId in people.Select(p => p.Tenant.Id).Prepend(host.Id))
        {
            try
            {
                await _cache.RemoveTenantAsync(tenantId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Clearing the cache of demo tenant {TenantId} failed", tenantId);
            }
        }
    }

    private async Task<bool> ReplaceAsync(
        TenantRecord host, IReadOnlyList<(TenantRecord Tenant, DemoClinicPerson Person)> people, CancellationToken ct)
    {
        // Due until the wipe replaces the row, so a demo service that restarts resets again and does not keep half a demo.
        await _tenants.UpdateAsync(
            host.Id, new TenantEdit(DemoConfig: new DemoConfigEdit(NextResetAt: _time.GetUtcNow().UtcDateTime)), ct);

        // The host last and wiped first: its seed may still be writing, and what it adds in between is left to the cascade.
        foreach (var (site, _) in people)
            await DrainAsync(site.Id, ct);
        await DrainAsync(host.Id, ct);

        if (!IsLiveDemo(await _tenants.GetAsync(host.Id, ct)))
            return false;

        // Each subject is found only through a row a later step deletes: the demo member by its host membership and each
        // person's owner by their site's membership, which the wipes take, and the persona by the team. Retired first, so
        // a reset that fails or is retried part-way never leaves one that nothing can find again.
        await RetireDemoSubjectAsync(await FindDemoMemberSubjectIdAsync(host.Id, ct), ct);
        foreach (var (site, _) in people)
        {
            if (IsLiveDemo(await _tenants.GetAsync(site.Id, ct)))
                await RetireDemoSubjectAsync(await FindPersonOwnerAsync(site.Id, ct), ct, leftOwnerless: site.Id);
        }

        await RetireDemoSubjectAsync(await FindClinicPersonaAsync(host, ct), ct);
        if (host.DemoConfig?.ClinicTeamId is { } teamId)
            await RemoveClinicTeamAsync(teamId, ct);

        await WipeAsync(host.Id, ct);
        foreach (var (site, _) in people)
            await WipeAsync(site.Id, ct);

        await ProvisionHeldAsync(host.Id, ct);
        return true;
    }

    /// <summary>
    /// Removes the clinic's team with everything it holds (<see cref="TeamRepository.LockProvisionedRemovalAsync"/>).
    /// Retiring the persona already removes it while the persona is its only member; this removes it whoever else
    /// has joined.
    /// </summary>
    private Task RemoveClinicTeamAsync(Guid teamId, CancellationToken ct) =>
        TeamReasonWrites.RunAsync<bool>(
            "demo clinic teardown",
            token => DbUnitOfWork.OpenPlatformAsync(_factory, token),
            (unit, token) => TeamRepository.LockProvisionedRemovalAsync(unit, teamId, token),
            _grantRevocation,
            _time.GetUtcNow().UtcDateTime,
            ct);

    /// <summary>
    /// Returns the clinic persona's saved views to their seeds and deletes any personal flag rule it holds
    /// (<see cref="DemoClinicSeeds.ReplaceAsync"/>), and puts each person's goals back to their seed
    /// (<see cref="DemoClinicSeeds.ResetGoalsAsync"/>). The team's rules are left as they are: neither the persona nor a
    /// visitor can change them. The persona is not retired, so the sessions visitors hold for it
    /// keep working. Holds the host's <see cref="ClinicLockClass"/> lock, so it cannot seed a persona a world reset is
    /// retiring, or seed beside a provision.
    /// </summary>
    /// <returns>Whether there was a persona to reset; false when no demo host or clinic exists.</returns>
    public async Task<bool> ResetVisitorStateAsync(CancellationToken ct = default)
    {
        var host = await _tenants.FindDemoTenantAsync(ct);
        if (host is null)
            return false;

        var reset = false;
        await using var guard = await _factory.CreatePlatformAsync(ct);
        await guard.HoldWhileAsync(ClinicLockClass, host.Id, async token =>
        {
            reset = false;
            if (await _tenants.GetAsync(host.Id, token) is not { } current
                || await FindClinicPersonaAsync(current, token) is not { } personaId)
                return;

            await DemoClinicSeeds.ReplaceAsync(_views, _rules, personaId, token);
            foreach (var (tenant, person) in await FindPeopleAsync(current, token))
            {
                await OnItsOwnAsync(person, async () =>
                {
                    if (await FindPersonOwnerAsync(tenant.Id, token) is { } ownerId)
                    {
                        await WriteGoalsAsync(
                            tenant,
                            (goals, now) => DemoClinicSeeds.ResetGoalsAsync(goals, person.Key, ownerId, personaId, now, _logger, token));
                    }
                }, token);
            }

            reset = true;
        }, ct);
        return reset;
    }

    /// <summary>
    /// Empties the tenant's tables in small steps (<see cref="TenantDrain"/>), so that the cascade of
    /// <see cref="WipeAsync"/> fits in one statement. A reset that stops here goes on from there the next time.
    /// </summary>
    private async Task DrainAsync(Guid tenantId, CancellationToken ct)
    {
        if (IsLiveDemo(await _tenants.GetAsync(tenantId, ct)))
            await TenantDrain.RunAsync(_factory, tenantId, ct);
    }

    /// <summary>
    /// Deletes the tenant's <c>tenants</c> row and re-inserts it with the same id, slug and share token
    /// (<see cref="SnapshotTenant"/>), letting the database's cascade from <c>tenants</c> clear what
    /// <see cref="DrainAsync"/> left in every table, then clears the tenant cache of it. A tenant that is
    /// not a live demo is left alone (<see cref="IsLiveDemo"/>): the new row would carry neither its flag nor the mark of
    /// its deletion.
    /// </summary>
    /// <remarks>
    /// The cascade keeps the wipe exhaustive without a hand-maintained table list to drift (guarded by
    /// <c>TenantDeleteCascadeTests</c>), and keeping the tenant's identity means cached tenant contexts and share links
    /// stay valid across it. Subjects and refresh tokens are not tenant-scoped, so the cascade does not reach them.
    /// </remarks>
    private async Task WipeAsync(Guid tenantId, CancellationToken ct)
    {
        await using var unit = await DbUnitOfWork.OpenPlatformAsync(_factory, ct);
        var tenants = new TenantRepository(unit);
        try
        {
            await unit.CommitAsync(async token =>
            {
                unit.EvictAtEnd(() => _publicAccessCache.Evict(tenantId));
                var current = await TenantRowWrites.ReadToReplaceAsync(unit, tenants, _tenantRows, tenantId, token);
                if (!IsLiveDemo(current))
                    return;

                await TenantDrain.PrepareCascadeAsync(unit.Context, token);
                await tenants.DeleteAsync(tenantId, token);
                await unit.Context.SaveChangesAsync(token);

                await tenants.CreateAsync(SnapshotTenant(current), token);
                await unit.Context.SaveChangesAsync(token);
            }, ct);
        }
        finally
        {
            // The wipe empties the tables but not the tenant cache, so without this the demo keeps
            // serving the data it just deleted until each entry's TTL expires.
            await _cache.RemoveTenantAsync(tenantId, CancellationToken.None);
        }
    }

    /// <summary>
    /// Tenant state that survives a wipe: identity and the demo's operational state (kind, clinic, schedule), with
    /// everything else at its provisioning default.
    /// </summary>
    private NewTenant SnapshotTenant(TenantRecord tenant)
    {
        var kind = tenant.DemoConfig?.Kind ?? DemoTenantKind.Host;
        return new(
            tenant.Slug,
            tenant.DisplayName,
            Id: tenant.Id,
            IsActive: tenant.IsActive,
            IsDemo: true,
            AllowAccessRequests: false,
            AllowPublicDocs: kind == DemoTenantKind.Host,
            OnboardingCompletedAt: _time.GetUtcNow().UtcDateTime,
            ShareTokenHash: tenant.ShareTokenHash,
            ShareTokenEncrypted: tenant.ShareTokenEncrypted,
            ShareTokenSetAt: tenant.ShareTokenSetAt,
            DemoConfig: new DemoTenantConfig(
                NextResetAt: null,
                _time.GetUtcNow().UtcDateTime,
                tenant.DemoConfig?.AccessMode ?? "open",
                tenant.DemoConfig?.BackfillDays ?? 90,
                tenant.DemoConfig?.IntervalMinutes ?? 5,
                tenant.DemoConfig?.ResetIntervalMinutes ?? 0,
                kind,
                tenant.DemoConfig?.ClinicTeamId,
                tenant.DemoConfig?.NextVisitorResetAt));
    }

    /// <summary>
    /// The tenant-row state a demo tenant is expected to hold. Applied at provisioning and
    /// re-applied by every reset, so a demo that predates one of these defaults picks it up.
    /// </summary>
    internal TenantEdit TenantDefaults(TenantRecord tenant) => new(
        // The web app's authenticated layout bounces a tenant whose onboarding is
        // incomplete to /setup, which would strand a signed-in demo visitor.
        OnboardingCompletedAt: tenant.OnboardingCompletedAt ?? _time.GetUtcNow().UtcDateTime,
        // A demo tenant has no owner to review access requests.
        AllowAccessRequests: false,
        // The demo's Scalar page prefills a working token, which needs the docs served on the
        // demo's own host.
        AllowPublicDocs: true);

    /// <summary>
    /// Retires a demo subject the reset has just unseated, the demo member or the clinic persona: deletes its refresh
    /// tokens, so no visitor session outlives the reset, then deletes the subject itself along with any membership it
    /// picked up, what it made, and a team it was the only member of (<see cref="ISubjectDeletion"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The session rows are the part this controls. It is not the case that the demo retains no
    /// visitor addresses at all: <c>AuditContextMiddleware</c> stamps
    /// the client address onto every <c>mutation_audit_log</c> row, so a visitor's
    /// address is recorded for each write they make and survives until the next reset clears the
    /// table by cascade. Nobody can read it in the meantime: <c>AuditController</c> gates on
    /// <c>audit.read</c>, which <see cref="Scope.DemoVisitorPermissions"/> excludes,
    /// so that exclusion is load-bearing and not merely tidy.
    /// </para>
    /// <para>
    /// Session rows written before addresses were scrubbed at the repository sink still carry a
    /// visitor address, and nothing backfills them: they are cleared by the first reset after
    /// deployment, along with the subject they belong to.
    /// </para>
    /// <para>
    /// Only ever called with a subject read from the demo host's own membership or the clinic's team; the
    /// <see cref="ISubjectRepository.IsDemoSubjectAsync"/> check makes that explicit rather than
    /// implied, because this deletes a global row and must never reach a real account.
    /// </para>
    /// <para>
    /// A membership outside the demo tenant is deleted rather than treated as a reason to
    /// keep the subject: an account anyone can obtain a session for has no business holding
    /// one, and leaving it would keep publicly-obtainable credentials alive against that
    /// tenant across every reset. That holds for an owner's membership too, so the removal
    /// does not refuse a last owner. It holds the owner lock of each tenant and names the
    /// ones it leaves without an owner, which is logged. <paramref name="leftOwnerless"/> is not
    /// logged: it is the site of a demo clinic person whose owner this is, left without an owner
    /// on purpose.
    /// </para>
    /// <para>
    /// <c>subjects</c> and <c>tenant_members</c> are not tenant-scoped, so these reads see
    /// every tenant — which is what makes the cleanup complete.
    /// </para>
    /// </remarks>
    private async Task RetireDemoSubjectAsync(Guid? subjectId, CancellationToken ct, Guid? leftOwnerless = null)
    {
        if (subjectId is null)
            return;

        if (await _subjects.IsDemoSubjectAsync(subjectId.Value, ct) is not true)
        {
            _logger.LogWarning(
                "Subject {SubjectId} held a demo place but is not a demo subject, so it was left in place",
                subjectId);
            return;
        }

        await _sessions.DeleteAllForSubjectAsync(subjectId.Value, ct);
        var deletion = await _deletion.DeleteAsync(subjectId.Value, evenLastOwner: true, ct);
        foreach (var tenant in deletion.TenantsLeftWithoutOwner.Where(t => t.TenantId != leftOwnerless))
        {
            _logger.LogWarning(
                "Retiring demo subject {SubjectId} left tenant {Slug} with no owner who can sign in",
                subjectId, tenant.Slug);
        }

        if (deletion.Change is SubjectChange.LastManagerOf stillManager)
        {
            _logger.LogError(
                "Demo subject {SubjectId} is the last manager of teams {TeamIds}, so it was kept",
                subjectId, string.Join(", ", stillManager.ManagedTeams.Select(t => t.TeamId)));
        }
    }

    /// <summary>
    /// The demo tenant's own role as it always reads, carrying <see cref="Scope.DemoVisitorPermissions"/>:
    /// <see cref="ConfigureAccessAsync"/> rewrites an existing role to it on every call so the role cannot
    /// drift, through the role edit every team reason follows (<see cref="TeamReasonWrites.EditRoleAsync"/>).
    /// </summary>
    private static TenantRoleEdit DemoRoleEdit => new("Demo Visitor", DemoRoleSlug, null, [.. Scope.DemoVisitorPermissions]);

    /// <summary>Ensures the demo tenant's own role exists (<see cref="DemoRoleEdit"/>).</summary>
    /// <remarks>
    /// Deliberately not the seed <c>admin</c> role: that includes <c>members.manage</c> and
    /// <c>roles.manage</c>, and role and direct permissions are unioned into a member's
    /// effective set, so holding either is the ability to grant oneself <c>*</c>. Anyone can
    /// get a session for the demo member, so it must not hold an escalation primitive.
    /// </remarks>
    private static async Task<Guid> EnsureDemoRoleAsync(
        ITenantMembershipRepository members, Guid tenantId, CancellationToken ct)
    {
        var roleId = await members.FindRoleIdBySlugAsync(tenantId, DemoRoleSlug, ct);
        if (roleId is null)
        {
            var created = await members.CreateRoleAsync(
                new NewTenantRole(tenantId, DemoRoleEdit.Name, DemoRoleSlug, null, [.. DemoRoleEdit.Permissions], IsSystem: true), ct);
            return created.Id;
        }

        return roleId.Value;
    }

    /// <summary>
    /// Grants the Public system subject every shareable read scope and lifts its 24-hour
    /// history limit, widening the tenant's public share view to the full history of every
    /// shareable category.
    /// </summary>
    /// <remarks>
    /// Written as direct permissions bounded by
    /// <see cref="Scope.PublicShareScopes"/>, not as the demo-visitor role. The
    /// Public subject serves the anonymous share viewer, and the other two writers of this
    /// membership — <c>MemberInviteController.SetMemberPermissions</c> and
    /// <c>ShareLinkService.SetScopesAsync</c> — both refuse anything outside that vocabulary.
    /// A third writer granting the write and administration atoms the demo member holds would
    /// leave the narrower two decorative, and would rest the whole property on
    /// <c>AuthenticationMiddleware</c> re-narrowing the grant on every share request.
    /// <para>
    /// Role assignments are cleared rather than left alone. Effective permissions are the union
    /// of role and direct permissions, so a role row left in place would widen the grant past
    /// that vocabulary and make setting <c>DirectPermissions</c> pointless. This is not
    /// hypothetical on an already-provisioned tenant: the code this replaced assigned the seed
    /// <c>admin</c> role to this exact membership, so the production demo tenant carries one,
    /// and provisioning is the only thing that will remove it.
    /// </para>
    /// <para>
    /// A link that a visitor turns on starts with the default category and 24 hours, as on any tenant, until the next
    /// provision or reset writes this grant again. <c>ShareLinkDto.NewLinkScopes</c>, the check of who may turn the
    /// link on, and <see cref="TenantMemberRecord.WithLimitOfLink"/> all rest on that one start.
    /// </para>
    /// </remarks>
    private async Task GrantPublicAccessAsync(
        ITenantMembershipRepository members, Guid tenantId, CancellationToken ct)
    {
        var publicMember = await members.FindPublicMemberAsync(tenantId, ct);

        if (publicMember is null)
        {
            _logger.LogWarning(
                "Public membership missing on demo tenant {TenantId} — its share link will expose nothing", tenantId);
            return;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        await members.SetLimitTo24HoursAsync(tenantId, publicMember.Id, false, now, ct);
        await members.SetDirectPermissionsAsync(tenantId, publicMember.Id, [.. Scope.PublicShareScopes], now, ct);

        if (publicMember.Roles.Count > 0)
        {
            _logger.LogInformation(
                "Removing {Count} role assignment(s) from the Public membership on demo tenant {TenantId}: " +
                "its grant is the share vocabulary alone",
                publicMember.Roles.Count, tenantId);
            await members.ReplaceRolesAsync(
                tenantId, publicMember.Id, publicMember.Roles.Select(r => r.RoleId).ToList(), [], now, ct);
        }
    }

    /// <summary>
    /// Ensures the demo membership exists on the demo-visitor role, creating its subject on
    /// first provision. The subject is created fresh and carries no global username, so
    /// it can never collide with — or resolve to — an operator's or invitee's account.
    /// </summary>
    private async Task EnsureDemoMemberAsync(
        ITenantMembershipRepository members, ISubjectRepository subjects, Guid tenantId, Guid demoRoleId, CancellationToken ct)
    {
        var member = await members.FindMemberByUsernameAsync(tenantId, DemoMemberUsername, ct);

        if (member is null)
        {
            // Anyone can obtain a session for this account, so it is flagged a demo subject and
            // refused wherever "authenticated" is read as "a person who signed up".
            var subjectId = await subjects.CreateAsync(
                new NewSubject(DemoMemberName, IsDemoSubject: true), ct);

            await members.AddMemberAsync(
                new NewTenantMember(
                    tenantId, subjectId, [demoRoleId], Label: DemoMemberName, Username: DemoMemberUsername, LimitTo24Hours: false)
                    { How = MembershipJoinHow.System, By = null },
                ct);
            return;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        await members.SetLimitTo24HoursAsync(tenantId, member.Id, false, now, ct);
        if (member.Roles.All(r => r.RoleId != demoRoleId))
            await members.ReplaceRolesAsync(tenantId, member.Id, [], [demoRoleId], now, ct);
    }
}
