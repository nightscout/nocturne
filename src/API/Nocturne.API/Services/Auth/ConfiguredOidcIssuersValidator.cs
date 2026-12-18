using Microsoft.Extensions.Options;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Refuses <c>Oidc:Providers</c> entries whose issuers have one stored form
/// (<see cref="OidcIssuer.Stored"/>): the sync keys rows, served ids and new ids by that form, so
/// two such entries would claim one row.
/// </summary>
public sealed class ConfiguredOidcIssuersValidator : IValidateOptions<OidcOptions>
{
    public ValidateOptionsResult Validate(string? name, OidcOptions options)
    {
        var firstEntries = new Dictionary<string, string>(StringComparer.Ordinal);
        var failures = new List<string>();
        for (var index = 0; index < options.Providers.Count; index++)
        {
            var provider = options.Providers[index];
            var entry = $"{OidcOptions.SectionName}:Providers:{index} ({provider.Name})";
            var issuer = OidcIssuer.Stored(provider.IssuerUrl);
            if (!firstEntries.TryAdd(issuer, entry))
            {
                failures.Add(
                    $"{firstEntries[issuer]} and {entry} have the same issuer {issuer}. "
                    + "Issuers that are different only by a trailing slash or by spaces are the same issuer.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
