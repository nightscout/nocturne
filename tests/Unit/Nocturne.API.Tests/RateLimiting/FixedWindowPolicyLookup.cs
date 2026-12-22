using Microsoft.AspNetCore.Http;
using Nocturne.API.Extensions;
using Nocturne.API.RateLimiting;

namespace Nocturne.API.Tests.RateLimiting;

/// <summary>Reads <see cref="ServiceRegistrationExtensions.FixedWindowPolicies"/> for the tests that check who applies a policy.</summary>
internal static class FixedWindowPolicyLookup
{
    /// <summary>The policies that bound the calling client, rather than a host or a clock face.</summary>
    public static IReadOnlyList<string> ClientAddressPolicyNames()
    {
        Func<HttpContext, string> client = ClientRateLimitKey.Resolve;
        return ServiceRegistrationExtensions.FixedWindowPolicies
            .Where(p => p.PartitionKey == client)
            .Select(p => p.Policy)
            .ToList();
    }

    public static int PermitLimit(string policy) =>
        ServiceRegistrationExtensions.FixedWindowPolicies.Single(p => p.Policy == policy).PermitLimit;
}
