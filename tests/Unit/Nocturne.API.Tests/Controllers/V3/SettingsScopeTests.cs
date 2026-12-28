using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// Who may list, read and write the v3 settings collection, decided by the scope each action of
/// <see cref="SettingsController"/> declares and the scopes each seeded role and Nightscout token kind
/// resolves to. Listing and the history need <see cref="Scope.SettingsAdmin"/>, as upstream's search
/// and history need <c>api:settings:admin</c>: the collection holds AAPS client-control pairing secrets.
/// </summary>
public class SettingsScopeTests
{
    private static IReadOnlySet<string> Role(string slug) =>
        Scope.NormalizeMemberPermissions(RoleSeeds.Permissions[slug]);

    private static IReadOnlySet<string> NightscoutToken(params string[] permissions) =>
        Scope.Normalize(ScopeTranslator.FromPermissions(permissions));

    private static readonly Dictionary<string, IReadOnlySet<string>> Credentials = new(StringComparer.Ordinal)
    {
        ["owner"] = Role(RoleSeeds.Owner),
        ["admin"] = Role(RoleSeeds.Admin),
        ["caretaker"] = Role(RoleSeeds.Caretaker),
        ["clinician"] = Role(RoleSeeds.Clinician),
        ["follower"] = Role(RoleSeeds.Follower),
        ["viewer"] = Role(RoleSeeds.Viewer),
        ["readable token"] = NightscoutToken("readable"),
        ["*:*:read token"] = NightscoutToken("*:*:read"),
        ["api:*:read token"] = NightscoutToken("api:*:read"),
        ["admin token"] = NightscoutToken("admin"),
        ["* token"] = NightscoutToken("*"),
        ["api:settings:admin token"] = NightscoutToken("api:settings:admin"),
        ["api:settings:* token"] = NightscoutToken("api:settings:*"),
        ["api:settings:read token"] = NightscoutToken("api:settings:read"),
        ["api:settings:create token"] = NightscoutToken("api:settings:create"),
        ["therapy.read grant"] = Scope.Normalize([Scope.TherapyRead]),
        ["therapy.readwrite grant"] = Scope.Normalize([Scope.TherapyReadWrite]),
        ["settings.admin grant"] = Scope.Normalize([Scope.SettingsAdmin]),
    };

    private static readonly string[] Listers =
        ["owner", "admin", "admin token", "* token", "api:settings:admin token", "api:settings:* token", "settings.admin grant"];

    private static readonly string[] Readers =
    [
        "owner", "admin", "caretaker", "clinician", "follower", "readable token", "*:*:read token", "api:*:read token",
        "admin token", "* token", "api:settings:* token", "api:settings:read token", "api:settings:create token",
        "therapy.read grant", "therapy.readwrite grant",
    ];

    private static readonly string[] Writers =
        ["owner", "admin", "admin token", "* token", "api:settings:* token", "api:settings:create token", "therapy.readwrite grant"];

    private static readonly string[] Writes =
    [
        nameof(SettingsController.CreateSettings),
        nameof(SettingsController.UpdateSettings),
        nameof(SettingsController.PatchSettings),
        nameof(SettingsController.DeleteSettings),
    ];

    public static TheoryData<string, bool> Search() => Expect(Listers);

    public static TheoryData<string, bool> ReadById() => Expect(Readers);

    public static TheoryData<string, string, bool> Write()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var action in Writes)
        {
            foreach (var credential in Credentials.Keys)
            {
                data.Add(action, credential, Writers.Contains(credential));
            }
        }

        return data;
    }

    private static TheoryData<string, bool> Expect(string[] allowed)
    {
        var data = new TheoryData<string, bool>();
        foreach (var credential in Credentials.Keys)
        {
            data.Add(credential, allowed.Contains(credential));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Search))]
    public void Search_needs_settings_admin(string credential, bool allowed) =>
        Decide(nameof(SettingsController.GetSettings), credential).Should().Be(allowed ? 200 : 403);

    [Theory]
    [MemberData(nameof(Search))]
    public void History_needs_settings_admin(string credential, bool allowed)
    {
        Decide(nameof(SettingsController.GetSettingsHistory), credential).Should().Be(allowed ? 200 : 403);
        Decide(nameof(SettingsController.GetSettingsHistorySinceHeader), credential).Should().Be(allowed ? 200 : 403);
    }

    [Theory]
    [MemberData(nameof(ReadById))]
    public void Read_by_id_needs_therapy_read(string credential, bool allowed) =>
        Decide(nameof(SettingsController.GetSettingsById), credential).Should().Be(allowed ? 200 : 403);

    [Theory]
    [MemberData(nameof(Write))]
    public void Writes_need_therapy_readwrite(string action, string credential, bool allowed) =>
        Decide(action, credential).Should().Be(allowed ? 200 : 403);

    [Fact]
    public void An_anonymous_caller_holding_therapy_read_cannot_search()
    {
        var context = Context(isAuthenticated: false, Scope.Normalize([Scope.TherapyRead]));

        ScopeOf(nameof(SettingsController.GetSettings)).OnAuthorization(context);

        context.Result.Should().BeOfType<UnauthorizedResult>();
    }

    /// <returns>200 when the action's scope admits the credential, else the refusal's status.</returns>
    private static int Decide(string action, string credential)
    {
        var context = Context(isAuthenticated: true, Credentials[credential]);

        ScopeOf(action).OnAuthorization(context);

        return context.Result switch
        {
            null => StatusCodes.Status200OK,
            ObjectResult { StatusCode: { } status } => status,
            StatusCodeResult result => result.StatusCode,
            var other => throw new InvalidOperationException($"Unexpected result {other.GetType().Name}"),
        };
    }

    private static RequireScopeAttribute ScopeOf(string action) =>
        typeof(SettingsController).GetMethod(action)!.GetCustomAttribute<RequireScopeAttribute>()
        ?? throw new InvalidOperationException($"{action} declares no scope");

    private static AuthorizationFilterContext Context(bool isAuthenticated, IReadOnlySet<string> grantedScopes)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = isAuthenticated };
        httpContext.Items["GrantedScopes"] = grantedScopes;

        return new AuthorizationFilterContext(
            new ActionContext(httpContext, new RouteData(), new ActionDescriptor()),
            []);
    }
}
