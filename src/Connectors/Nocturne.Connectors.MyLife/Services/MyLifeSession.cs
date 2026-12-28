using Nocturne.Connectors.Core.Models;

namespace Nocturne.Connectors.MyLife.Services;

/// <summary>
///     What a MyLife sign-in gives. It is kept in the <see cref="ConnectorSession"/> of its token, so the token and
///     the person it reads are stored, replaced and dropped together.
/// </summary>
/// <param name="ServiceUrl">Where the data of the account is read.</param>
/// <param name="AuthToken">The token of the sign-in.</param>
/// <param name="PatientId">The person whose data is read.</param>
/// <param name="PatientEmail">The email address the account lists for that person, or null.</param>
public sealed record MyLifeSession(string ServiceUrl, string AuthToken, string PatientId, string? PatientEmail)
{
    private const string ServiceUrlKey = "ServiceUrl";
    private const string PatientIdKey = "PatientId";
    private const string PatientEmailKey = "PatientEmail";

    public IReadOnlyDictionary<string, string> ToMetadata()
    {
        var metadata = new Dictionary<string, string>
        {
            [ServiceUrlKey] = ServiceUrl,
            [PatientIdKey] = PatientId,
        };
        if (PatientEmail is not null)
            metadata[PatientEmailKey] = PatientEmail;
        return metadata;
    }

    public static MyLifeSession? From(ConnectorSession? cached) =>
        cached?.Metadata?.GetValueOrDefault(ServiceUrlKey) is { } serviceUrl
        && cached.Metadata.GetValueOrDefault(PatientIdKey) is { } patientId
            ? new MyLifeSession(serviceUrl, cached.Token, patientId, cached.Metadata.GetValueOrDefault(PatientEmailKey))
            : null;
}
