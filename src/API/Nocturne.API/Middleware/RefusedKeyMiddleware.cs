using Nocturne.API.Services.Auth.RefusedKeys;

namespace Nocturne.API.Middleware;

/// <summary>
/// Hands each request to <see cref="RefusedKeyReporter"/> once it is answered. It wraps
/// <see cref="AuthenticationMiddleware"/>, because only the end of the request knows that no other
/// credential signed it in. A request that throws says nothing about its key
/// (<see cref="CredentialFailure"/>) and is not reported.
/// </summary>
public sealed class RefusedKeyMiddleware(RequestDelegate next, RefusedKeyReporter reporter)
{
    public async Task InvokeAsync(HttpContext context)
    {
        await next(context);
        reporter.Observe(context);
    }
}
