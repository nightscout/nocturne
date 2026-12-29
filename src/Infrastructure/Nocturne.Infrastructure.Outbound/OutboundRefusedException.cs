namespace Nocturne.Infrastructure.Outbound;

/// <summary>
/// An outbound request the server declined to make: the host could not be found, it resolves to
/// an address a user-supplied target may not reach, a header holds a value no header carries, or it
/// was answered with a redirect that would carry its body to another origin.
/// </summary>
/// <remarks>
/// <see cref="Exception.Message"/> names the cause for the person who reads the result, and says
/// more than the transport could: a host that could not be found, an address that is refused and
/// a header that is refused are the same <see cref="HttpRequestException"/> to a caller that only
/// sees the base type. A caller translating fetch failures into its own wording must pass this one
/// through rather than substitute a generic "could not connect".
/// </remarks>
/// <param name="message">What was refused and why, for the person who reads the result.</param>
/// <param name="isFinal">
/// True when the same request is refused again whatever the network does, as a header value is.
/// A name that does not resolve can resolve a moment later, so a refusal is not final unless its
/// thrower says so.
/// </param>
public sealed class OutboundRefusedException(string message, bool isFinal = false) : HttpRequestException(message)
{
    /// <summary>
    /// True when sending the request again is refused the same way, so a caller does not retry it.
    /// </summary>
    public bool IsFinal { get; } = isFinal;

    /// <summary>
    /// True when the address is on the server's own network and <see cref="IPrivateAddressRule"/> does not
    /// permit it, which a platform administrator can change.
    /// </summary>
    public bool IsPrivateAddress { get; init; }
}
