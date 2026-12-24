using System.IdentityModel.Tokens.Jwt;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.FreeStyle.Services;

/// <summary>The headers LibreLinkUp wants on every request of a session.</summary>
internal static class LibreRequestHeaders
{
    public static Dictionary<string, string> For(string token, ILogger logger)
    {
        var headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" };
        if (AccountIdHash(token, logger) is { } hash)
            headers["Account-Id"] = hash;
        return headers;
    }

    private static string? AccountIdHash(string token, ILogger logger)
    {
        try
        {
            if (new JwtSecurityTokenHandler().ReadToken(token) is not JwtSecurityToken jwt)
            {
                logger.LogWarning("LibreLinkUp token is not a valid JWT");
                return null;
            }

            if (jwt.Claims.FirstOrDefault(c => c.Type == "id")?.Value is { Length: > 0 } id)
                return HashUtils.Sha256Hex(id);

            logger.LogWarning("LibreLinkUp token missing id claim");
        }
        catch (ArgumentException)
        {
            logger.LogWarning("LibreLinkUp token is not a valid JWT");
        }

        return null;
    }
}
