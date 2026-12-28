using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Nocturne.API.Controllers.Authentication;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.RateLimiting;
using Nocturne.Core.Constants;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

/// <summary>
/// Guards the bounds on the passkey ceremonies. Every one of them is reachable without a session,
/// and one — recovery-code verification — takes a secret a person types, so the sweep pins the rule
/// that an anonymous ceremony carries a ceiling rather than today's endpoint list.
/// </summary>
public class PasskeyRateLimitTests
{
    [Fact]
    public void EveryAnonymousPasskeyCeremony_CarriesAClientAddressPolicy()
    {
        var ceremonies = AnonymousCeremonies();

        // A sweep that discovers nothing would pass while guarding nothing.
        ceremonies.Should().HaveCountGreaterThan(10,
            "the scan should discover the anonymous passkey ceremonies");

        var uncovered = ceremonies
            .Where(a => PolicyOn(a) is null)
            .Select(a => a.Name)
            .ToList();

        uncovered.Should().BeEmpty(
            "an anonymous ceremony with no ceiling can be replayed without bound. Uncovered: "
            + string.Join(", ", uncovered));

        ceremonies.Select(PolicyOn).Distinct().Should().BeSubsetOf(FixedWindowPolicyLookup.ClientAddressPolicyNames(),
            "a ceremony is bounded per calling client");
    }

    /// <summary>
    /// Each ceremony's ceiling, pinned so widening one is a deliberate edit rather than a side
    /// effect of renaming a policy.
    /// </summary>
    [Theory]
    [InlineData(nameof(PasskeyController.LoginOptions), "passkey-login")]
    [InlineData(nameof(PasskeyController.DiscoverableLoginOptions), "passkey-login")]
    [InlineData(nameof(PasskeyController.LoginComplete), "passkey-login")]
    [InlineData(nameof(PasskeyController.RegisterOptions), "passkey-register")]
    [InlineData(nameof(PasskeyController.RegisterComplete), "passkey-register")]
    [InlineData(nameof(PasskeyController.RecoveryModeRedeem), "login-handoff")]
    [InlineData(nameof(PasskeyController.InviteOptions), "passkey-register")]
    [InlineData(nameof(PasskeyController.InviteComplete), "passkey-register")]
    [InlineData(nameof(PasskeyController.RecoveryVerify), "passkey-recovery")]
    [InlineData(nameof(PasskeyController.AccessRequestOptions), "passkey-access-request")]
    [InlineData(nameof(PasskeyController.AccessRequestComplete), "passkey-access-request")]
    public void EachCeremony_CarriesItsOwnPolicy(string action, string policy)
    {
        PolicyOn(Action(action)).Should().Be(policy);
    }

    /// <summary>
    /// The management actions are reached with a session, which is its own ceiling. A limit landing
    /// on them would throttle a signed-in person for the sake of an attacker who has to sign in
    /// first.
    /// </summary>
    [Theory]
    [InlineData(nameof(PasskeyController.ListCredentials))]
    [InlineData(nameof(PasskeyController.RemoveCredential))]
    [InlineData(nameof(PasskeyController.RegenerateRecoveryCodes))]
    [InlineData(nameof(PasskeyController.GetRecoveryStatus))]
    [InlineData(nameof(PasskeyController.CompleteOnboarding))]
    public void SessionGatedManagement_CarriesNoPolicy(string action)
    {
        PolicyOn(Action(action)).Should().BeNull();
    }

    /// <summary>
    /// The ceiling over the real pipeline. The limiter runs ahead of tenant resolution, so a caller
    /// grinding recovery codes is turned away before the subject lookup and before the audit row a
    /// failure would write.
    /// </summary>
    /// <remarks>
    /// The test server gives a connection no address, so every request without a signed one shares one
    /// window. Each caller here signs an address of its own.
    /// </remarks>
    [Fact]
    public async Task RecoveryVerify_TurnsAwayTheAttemptPastTheCeiling_OfThatAddressAlone()
    {
        var permitLimit = FixedWindowPolicyLookup.PermitLimit("passkey-recovery");

        await using var factory = new AuthenticationTestFactory();
        using var client = factory.CreateClient();

        for (var attempt = 1; attempt <= permitLimit; attempt++)
        {
            var allowed = await VerifyAsync(client, "203.0.113.7");
            allowed.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests,
                $"attempt {attempt} is within the ceiling of {permitLimit}");
        }

        var rejected = await VerifyAsync(client, "203.0.113.7");
        var neighbour = await VerifyAsync(client, "203.0.113.8");

        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        neighbour.StatusCode.Should().NotBe(HttpStatusCode.TooManyRequests, "another address has its own window");
    }

    private static Task<HttpResponseMessage> VerifyAsync(HttpClient client, string address)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/passkey/recovery/verify")
        {
            Content = JsonContent.Create(new { username = "test", code = "AAAAA-BBBBB" }),
        };
        request.Headers.Add(ServiceNames.Headers.ClientIp, address);
        request.Headers.Add(ServiceNames.Headers.ClientIpSignature,
            ClientAddressSignature.Of(address, AuthenticationTestFactory.ApiSecret));
        return client.SendAsync(request);
    }

    private static string? PolicyOn(MethodInfo action) =>
        action.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName;

    private static MethodInfo Action(string name) =>
        typeof(PasskeyController).GetMethod(name)
        ?? throw new InvalidOperationException($"No action named {name} on PasskeyController.");

    private static List<MethodInfo> AnonymousCeremonies() =>
        typeof(PasskeyController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes<HttpPostAttribute>().Any()
                && m.GetCustomAttribute<AllowAnonymousAttribute>() is not null)
            .ToList();
}
