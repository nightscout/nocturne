namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     The source refused a request on a session it had just issued, so the account it signed in as
///     cannot see the data asked for. See <see cref="BaseConnectorService{TConfig}.ExecuteWithRetryAsync{T}"/>.
/// </summary>
/// <param name="message">What the tenant is told; it ends up in the connector's last error.</param>
/// <param name="inner">The refusal of the new session.</param>
public sealed class SourceRefusedAccessException(string message, HttpRequestException inner)
    : HttpRequestException(message, inner, inner.StatusCode);
