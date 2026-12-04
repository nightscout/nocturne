namespace Nocturne.API.Attributes;

/// <summary>
/// Marks an action whose unhandled exceptions are shaped by
/// <see cref="Middleware.ApiErrorEnvelopeHandler"/> into the error envelope its API version uses.
/// </summary>
/// <remarks>
/// Opt-in per action: an action without it keeps the framework's default
/// <c>ProblemDetails</c> response.
/// </remarks>
/// <seealso cref="Middleware.ApiErrorEnvelopeHandler"/>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ErrorEnvelopeAttribute : Attribute
{
    /// <summary>
    /// The V1 and V3 <c>message</c> and the ProblemDetails detail of a 500, for an action whose
    /// Nightscout counterpart answers a fixed text of its own. Null keeps the handler's text.
    /// </summary>
    public string? Message { get; init; }
}
