using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Middleware.Handlers;

/// <summary>
/// Interface for authentication handlers in the middleware pipeline.
/// Handlers are executed in order of priority (lowest first).
/// </summary>
public interface IAuthHandler
{
    /// <summary>
    /// Handler priority. Lower values execute first. <see cref="AuthenticationMiddleware"/> sorts the
    /// handlers by it, and handlers of equal priority run in registration order.
    /// </summary>
    int Priority { get; }

    /// <summary>
    /// Display name for logging
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Attempt to authenticate the request.
    /// </summary>
    /// <param name="context">HTTP context</param>
    /// <returns>
    /// AuthResult.Success if credentials are valid,
    /// AuthResult.Failure if credentials are invalid,
    /// AuthResult.Skip if this handler doesn't recognize the credentials
    /// </returns>
    Task<AuthResult> AuthenticateAsync(HttpContext context);
}
