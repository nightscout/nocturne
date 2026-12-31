using System.Reflection;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Unit.Services.Realtime;

/// <summary>
/// Unit tests for <see cref="RealtimeCategories"/> — the SignalR group allowlist. Pins the invariant
/// that the native V4 categories never collide with the legacy v1 collection names, so a v4 broadcast
/// can never land on a v1 group (and vice versa).
/// </summary>
public class RealtimeCategoriesTests
{
    [Fact]
    public void V1AndV4Categories_AreDisjoint()
    {
        RealtimeCategories.V1.Intersect(RealtimeCategories.V4).Should().BeEmpty();
    }

    [Fact]
    public void All_IsUnionOfV1AndV4()
    {
        RealtimeCategories.All.Should().HaveCount(RealtimeCategories.V1.Length + RealtimeCategories.V4.Length);
        RealtimeCategories.All.Should().BeEquivalentTo([.. RealtimeCategories.V1, .. RealtimeCategories.V4]);
    }

    [Fact]
    public void EverySubscribableCategory_HasAGoverningScope()
    {
        // DataHub.Subscribe joins a category group only when the credential satisfies the scope this
        // map lists, so a category in All but absent from the map is unsubscribable — the fail-closed
        // direction, but a silent one. This makes adding a category without classifying it fail here.
        RealtimeCategories.All.Should().BeSubsetOf(RealtimeCategories.GoverningScopes.Keys);
    }

    [Fact]
    public void EveryGoverningScope_IsARealReadScope()
    {
        RealtimeCategories.GoverningScopes.Values.Distinct()
            .Should().BeSubsetOf(Scope.AllScopes);
    }

    /// <summary>
    /// A settings event carries the whole document as written, so the stream needs what listing the
    /// collection needs.
    /// </summary>
    [Fact]
    public void The_settings_stream_needs_what_the_settings_search_needs()
    {
        var search = typeof(SettingsController)
            .GetMethod(nameof(SettingsController.GetSettings))!
            .GetCustomAttribute<RequireScopeAttribute>()!;

        search.Scopes.Should().Equal(RealtimeCategories.GoverningScopes[RealtimeCategories.Settings]);
    }

    public static TheoryData<string, bool> SettingsSubscribers() => new()
    {
        { RoleSeeds.Owner, true },
        { RoleSeeds.Admin, true },
        { RoleSeeds.Caretaker, false },
        { RoleSeeds.Clinician, false },
        { RoleSeeds.Viewer, false },
        { RoleSeeds.Follower, false },
    };

    [Theory]
    [MemberData(nameof(SettingsSubscribers))]
    public void Only_a_settings_admin_role_receives_settings_events(string role, bool receives) =>
        Hub(Scope.NormalizeMemberPermissions(RoleSeeds.Permissions[role]))
            .MayReceiveCategory(RealtimeCategories.Settings).Should().Be(receives);

    [Theory]
    [InlineData("readable")]
    [InlineData("*:*:read")]
    [InlineData("api:settings:read")]
    public void A_Nightscout_read_token_receives_no_settings_events(string permission) =>
        Hub(Scope.Normalize(ScopeTranslator.FromPermissions([permission])))
            .MayReceiveCategory(RealtimeCategories.Settings).Should().BeFalse();

    [Fact]
    public void A_Nightscout_settings_admin_token_receives_settings_events() =>
        Hub(Scope.Normalize(ScopeTranslator.FromPermissions(["api:settings:admin"])))
            .MayReceiveCategory(RealtimeCategories.Settings).Should().BeTrue();

    private static HubAuthorization Hub(IReadOnlySet<string> scopes) =>
        new(Guid.NewGuid(), scopes, HubCredentialKind.Subject, Guid.NewGuid(), HistoryClamped: false);
}
