using System.Security.Cryptography;
using System.Text;
using Nocturne.Core.Constants;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>Signs a client address as the web server does for <see cref="ServiceNames.Headers.ClientIpSignature"/>.</summary>
public static class ClientAddressSignature
{
    public static string Of(string address, string instanceKey) =>
        Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(instanceKey), Encoding.UTF8.GetBytes(address)));
}
