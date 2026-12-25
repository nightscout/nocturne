using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     A connector that signs in to its source through an <see cref="AuthTokenProviderBase{TConfig}"/>.
///     The base runs the sign-in once before the sync and hands the sync a <see cref="TokenSession"/>, so a
///     sign-in that fails always reaches the tenant with its reason.
/// </summary>
public abstract class TokenConnectorService<TConfig, TTokenProvider> : BaseConnectorService<TConfig>
    where TConfig : BaseConnectorConfiguration
    where TTokenProvider : AuthTokenProviderBase<TConfig>
{
    protected TokenConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<TConfig> serverResolver,
        ILogger logger,
        IRetryDelayStrategy retryDelayStrategy,
        TTokenProvider tokenProvider,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null
    )
        : base(httpClient, serverResolver, logger, retryDelayStrategy, timeProvider, publisher)
    {
        TokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
    }

    /// <summary>
    ///     For what a sync reads off the provider besides the token, such as the cached session's
    ///     metadata. A sync takes its token from its <see cref="TokenSession"/>.
    /// </summary>
    protected TTokenProvider TokenProvider { get; }

    /// <summary>
    ///     Whether this run signs in at all. A run with nothing to fetch answers <c>false</c>, so it
    ///     neither asks the source for a token nor fails on a bad one, and its sync must not read the
    ///     <see cref="TokenSession.Token"/>.
    /// </summary>
    protected virtual bool NeedsSignIn(SyncRequest request, TConfig config) => true;

    /// <summary>A run that does not sign in fetches nothing, so it resumes from nothing.</summary>
    private protected sealed override IEnumerable<ResumeKey> RunResumesFrom(SyncRequest request, TConfig config) =>
        NeedsSignIn(request, config) ? base.RunResumesFrom(request, config) : [];

    /// <summary>
    ///     Work that has to precede the sign-in, such as seeding the provider with stored secrets or
    ///     announcing the step. Runs only when <see cref="NeedsSignIn"/> does.
    /// </summary>
    protected virtual Task PrepareSignInAsync(TConfig config, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>
    ///     The rest of the sign-in once the source has issued a token, such as reading which account
    ///     the token belongs to. Answering <c>false</c> fails the run as a refused sign-in, with the
    ///     reason recorded through <see cref="BaseConnectorService{TConfig}.TrackFailedAuthentication"/>.
    /// </summary>
    protected virtual Task<bool> CompleteSignInAsync(
        TConfig config, TokenSession session, CancellationToken cancellationToken) =>
        Task.FromResult(true);

    /// <summary>
    ///     Stores what the source rotated or gave in the sign-in just done, read off the provider's cached
    ///     session. Runs after every sign-in of the run, a repeated one too, and before
    ///     <see cref="CompleteSignInAsync"/>, so that a spent refresh token never stays the stored one.
    /// </summary>
    protected virtual Task StoreSignInAsync(TConfig config, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The sign-in is <see cref="PerformSyncInternalAsync"/>'s, so the run has signed in only once it says so.</summary>
    protected sealed override bool SignsInBeforeSync => false;

    /// <summary>
    ///     The sync, with the sign-in already done. Everything <see cref="BaseConnectorService{TConfig}.PerformSyncInternalAsync"/>
    ///     says of a sync holds here.
    /// </summary>
    protected abstract Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        TConfig config,
        TokenSession session,
        CancellationToken cancellationToken);

    /// <inheritdoc />
    protected sealed override async Task<SyncResult> PerformSyncInternalAsync(
        SyncRequest request,
        TConfig config,
        CancellationToken cancellationToken)
    {
        if (!NeedsSignIn(request, config))
            return await SyncWithTokenAsync(request, config, new TokenSession(null, null), cancellationToken);

        return await SignInAsync(config, cancellationToken) is { } session
            ? await SyncWithTokenAsync(request, config, session, cancellationToken)
            : AuthenticationFailedResult();
    }

    /// <summary>
    ///     Signs in as a sync does, for work that reads the source outside one; <c>null</c> when the
    ///     sign-in was refused.
    /// </summary>
    protected async Task<TokenSession?> SignInAsync(TConfig config, CancellationToken cancellationToken)
    {
        await PrepareSignInAsync(config, cancellationToken);

        var token = await ValidTokenAsync(config, cancellationToken);
        if (token is null)
            return null;

        // A run asks for several things, some at once, and each one whose session is refused signs in again.
        // Refused credentials are not sent a second time.
        var renewing = new SemaphoreSlim(1, 1);
        ConnectorSyncReason? refusal = null;
        var session = new TokenSession(token, async () =>
        {
            await renewing.WaitAsync(cancellationToken);
            try
            {
                if (refusal is { } refused)
                {
                    TrackFailedAuthentication(refused);
                    return null;
                }

                // The next run signs in with what is stored now.
                if (config.StoredSecretsReplaced)
                {
                    TrackFailedAuthentication(ConnectorSyncReason.SignInUnavailable);
                    return null;
                }

                var renewed = await SignInAgainAsync(config, cancellationToken);
                if (!string.IsNullOrEmpty(renewed))
                {
                    await StoreSignInAsync(config, cancellationToken);
                    DropReplacedSession(config);
                }

                if (string.IsNullOrEmpty(renewed) && ConnectorSignInHold.Refuses(TokenProvider.SignInFailureReason))
                    refusal = TokenProvider.SignInFailureReason;
                return renewed;
            }
            finally
            {
                renewing.Release();
            }
        });
        await StoreSignInAsync(config, cancellationToken);
        var completed = await CompleteSignInAsync(config, session, cancellationToken);
        DropReplacedSession(config);
        if (!completed)
            return null;

        await SignedInAsync(config, cancellationToken);
        return session;
    }

    /// <summary>
    ///     Keeps a session of replaced secrets (<see cref="BaseConnectorConfiguration.StoredSecretsReplaced"/>)
    ///     from the next run. This run goes on with the token it holds.
    /// </summary>
    private void DropReplacedSession(TConfig config)
    {
        if (config.StoredSecretsReplaced)
            TokenProvider.InvalidateToken();
    }

    /// <summary>
    ///     The run's token, or <c>null</c> once the provider's
    ///     <see cref="AuthTokenProviderBase{TConfig}.SignInFailureReason"/> is recorded, so that
    ///     <see cref="BaseConnectorService{TConfig}.AuthenticationFailedResult"/> reports it.
    /// </summary>
    private async Task<string?> ValidTokenAsync(TConfig config, CancellationToken cancellationToken)
    {
        var token = await TokenProvider.GetValidTokenAsync(config, cancellationToken);
        if (!string.IsNullOrEmpty(token))
            return token;

        TrackFailedAuthentication(TokenProvider.SignInFailureReason);
        return null;
    }

    private Task<string?> SignInAgainAsync(TConfig config, CancellationToken cancellationToken)
    {
        TokenProvider.InvalidateToken();
        return ValidTokenAsync(config, cancellationToken);
    }
}
