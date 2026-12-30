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

    /// <summary>
    /// <see cref="IAppPushTokenRepository.RegisterAsync"/> for an app the operator allowed. Null for any other app, and
    /// nothing is stored.
    /// </summary>
    public async Task<(AppPushTokenOutcome Outcome, AppPushTokenRecord? Token)?> RegisterAsync(
        AppPushOwner owner, AppPushTokenWrite write, Guid? replaces, CancellationToken ct) =>
        options.CurrentValue.AllowedAppIds.Contains(write.AppId, StringComparer.Ordinal)
            ? await tokens.RegisterAsync(owner, write, replaces, MaxPerGrantAndKind, ct)
            : null;
}
