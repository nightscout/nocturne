using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.AppPush;

/// <summary>The rules of this server for the push tokens that apps register (<see cref="IAppPushTokenRepository"/>).</summary>
public sealed class AppPushTokens(
    IAppPushTokenRepository tokens,
    ITenantMembershipRepository members,
    ITenantAccessor tenant,
    IOptionsMonitor<AppPushOptions> options,
    TimeProvider time)
{
    /// <summary>
    /// A person has one grant for an app on all their phones, and each phone can hold more than one token of a kind. Each
    /// kind has room of its own, so tokens that come and go do not take the room of the others.
    /// </summary>
    public const int MaxPerGrantAndKind = 20;

    /// <summary>
    /// How long a token serves after its app last registered it, which an app does each time it starts. Then it gets no
    /// push, and <see cref="BackgroundServices.NotificationCleanupJob"/> deletes it.
    /// </summary>
    public static readonly TimeSpan UnusedAfter = TimeSpan.FromDays(60);

    /// <summary>Whether this server sends pushes. Nothing sends them yet.</summary>
    public static bool CanSend => false;

    /// <summary>
    /// <see cref="IAppPushTokenRepository.RegisterAsync"/> for an app the operator allowed. Null for any other app, and
    /// nothing is stored.
    /// </summary>
    public async Task<(AppPushTokenOutcome Outcome, AppPushTokenRecord? Token)?> RegisterAsync(
        AppPushOwner owner, AppPushSignIn signIn, AppPushTokenWrite write, Guid? replaces, CancellationToken ct) =>
        IsAllowed(write.AppId)
            ? await tokens.RegisterAsync(owner, signIn, write, replaces, MaxPerGrantAndKind, ct)
            : null;

    /// <summary>
    /// The tokens of <paramref name="kind"/> on the current site that may get a push now. Whatever sends one asks here just
    /// before it sends, and keeps no answer.
    /// </summary>
    /// <remarks>
    /// What is final deletes a token: a revoked grant, a sign-out, a removed member. What can come back only leaves it out
    /// here: an inactive site or account, a membership that is paused or past its end, a role or a grant without
    /// <c>glucose.read</c>, an app the operator no longer allows.
    /// </remarks>
    public async Task<IReadOnlyList<AppPushTarget>> GetSendableAsync(string kind, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        List<AppPushTarget> sendable = [];
        foreach (var ofPerson in (await tokens.GetOfSignedInAppsAsync(kind, now - UnusedAfter, now, ct))
            .Where(target => IsAllowed(target.AppId))
            .GroupBy(target => target.Owner.SubjectId))
        {
            if (await members.ReadSubjectMembershipAsync(ofPerson.Key, tenant.TenantId, now, ct)
                is not { IsActive: true, Membership.Access.EffectivePermissions: { } permissions })
                continue;

            sendable.AddRange(ofPerson.Where(target => Scope.Satisfies(
                MemberScopeResolver.Resolve(permissions, AuthType.OAuthAccessToken, Scope.Normalize(target.GrantScopes)),
                Scope.GlucoseRead)));
        }

        return sendable;
    }

    private bool IsAllowed(string appId) => options.CurrentValue.AllowedAppIds.Contains(appId, StringComparer.Ordinal);
}
