using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.Core.Contracts.AppPush;

namespace Nocturne.API.Services.AppPush;

/// <summary>The rules of this server for the push tokens that apps register (<see cref="IAppPushTokenRepository"/>).</summary>
public sealed class AppPushTokens(IAppPushTokenRepository tokens, IOptionsMonitor<AppPushOptions> options)
{
    /// <summary>
    /// A person has one grant for an app on all their phones, and each phone can hold more than one token of a kind. Each
    /// kind has room of its own, so tokens that come and go do not take the room of the others.
    /// </summary>
    public const int MaxPerGrantAndKind = 20;

    /// <summary>Whether this server sends pushes. Nothing sends them yet.</summary>
    public static bool CanSend => false;

    /// <summary>Whether the operator lets the app <paramref name="appId"/> register tokens.</summary>
    public bool Allows(string appId) => options.CurrentValue.AllowedAppIds.Contains(appId, StringComparer.Ordinal);

    /// <inheritdoc cref="IAppPushTokenRepository.RegisterAsync"/>
    public Task<(AppPushTokenOutcome Outcome, AppPushTokenRecord? Token)> RegisterAsync(
        AppPushOwner owner, AppPushTokenWrite write, Guid? replaces, CancellationToken ct) =>
        tokens.RegisterAsync(owner, write, replaces, MaxPerGrantAndKind, ct);
}
