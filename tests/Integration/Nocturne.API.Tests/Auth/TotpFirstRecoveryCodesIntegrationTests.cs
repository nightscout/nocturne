using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// The authenticator step that completes a sign-in gives a member who holds a passkey and has never
/// held recovery codes their first set, when the caller shows them
/// (<see cref="IRecoveryCodeService.GenerateFirstCodesForSignInAsync"/>). A member with no passkey,
/// with any recovery code row, or a caller that does not show them, gets none.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class TotpFirstRecoveryCodesIntegrationTests : ApiIntegrationTestBase
{
    public TotpFirstRecoveryCodesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Fact]
    public async Task A_passkey_holder_with_no_codes_gets_a_working_first_set_at_the_authenticator_step()
    {
        var (subjectId, secret) = await SeedMemberAsync("First Codes Member", withPasskey: true);

        var codes = await LoginAsync(subjectId, secret, showsRecoveryCodes: true);

        codes.Should().HaveCount(8);
        (await CodeRowsAsync(subjectId)).Should().Be(8);
        (await WithCodesAsync(service => service.VerifyAndConsumeAsync(subjectId, codes![0]))).Should().BeTrue();
    }

    [Fact]
    public async Task A_caller_that_does_not_show_codes_gets_none_and_stores_none()
    {
        var (subjectId, secret) = await SeedMemberAsync("Stale Page Member", withPasskey: true);

        (await LoginAsync(subjectId, secret, showsRecoveryCodes: false)).Should().BeNull();

        (await CodeRowsAsync(subjectId)).Should().Be(0);
    }

    [Fact]
    public async Task A_member_with_no_passkey_gets_none_and_stores_none()
    {
        var (subjectId, secret) = await SeedMemberAsync("Provider Only Member", withPasskey: false);

        (await LoginAsync(subjectId, secret, showsRecoveryCodes: true)).Should().BeNull();

        (await CodeRowsAsync(subjectId)).Should().Be(0);
    }

    [Fact]
    public async Task A_member_whose_codes_are_used_up_gets_none()
    {
        var (subjectId, secret) = await SeedMemberAsync("Used Up Member", withPasskey: true);
        await WithCodesAsync(async service =>
        {
            foreach (var code in await service.GenerateCodesAsync(subjectId))
                await service.VerifyAndConsumeAsync(subjectId, code);
            return true;
        });

        (await LoginAsync(subjectId, secret, showsRecoveryCodes: true)).Should().BeNull();

        (await WithCodesAsync(service => service.GetRemainingCountAsync(subjectId))).Should().Be(0);
    }

    [Fact]
    public async Task A_member_whose_codes_were_reset_gets_none_and_stays_reset()
    {
        var (subjectId, secret) = await SeedMemberAsync("Reset Member", withPasskey: true);
        await WithCodesAsync(async service =>
        {
            await service.GenerateCodesAsync(subjectId);
            await service.InvalidateAllAsync(subjectId);
            return true;
        });

        (await LoginAsync(subjectId, secret, showsRecoveryCodes: true)).Should().BeNull();

        (await WithCodesAsync(service => service.WereCodesResetAsync(subjectId))).Should().BeTrue();
    }

    private async Task<List<string>?> LoginAsync(Guid subjectId, byte[] secret, bool showsRecoveryCodes)
    {
        SignInFactor primary;
        await using (var conn = await OpenPostgresAsync())
            primary = await AuthTestHelpers.PrimaryFactorOfAsync(conn, subjectId);
        var stepUpToken = await WithTenantScopeAsync(services => services.GetRequiredService<ITotpService>()
            .CreateStepUpTokenAsync(subjectId, Fixture.TenantId, admittedByInvite: false, primary));
        var code = TotpHelper.ComputeTotp(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        using var client = CreateHttpClient(ServiceNames.NocturneApi);
        using var response = await client.PostAsJsonAsync(
            "/api/auth/totp/login", new { stepUpToken, code, showsRecoveryCodes });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        var root = JsonDocument.Parse(body).RootElement;
        root.GetProperty("accessToken").GetString().Should().NotBeNullOrEmpty();
        return root.TryGetProperty("recoveryCodes", out var codes) && codes.ValueKind == JsonValueKind.Array
            ? codes.EnumerateArray().Select(c => c.GetString()!).ToList()
            : null;
    }

    private async Task<(Guid SubjectId, byte[] Secret)> SeedMemberAsync(string name, bool withPasskey)
    {
        await using var conn = await OpenPostgresAsync();
        var (subjectId, _) = withPasskey
            ? await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, name)
            : await AuthTestHelpers.SeedSubjectWithoutPasskeyAsync(conn, Fixture.TenantId, name);

        var secret = TotpHelper.GenerateSecret();
        await WithTenantScopeAsync(services => services.GetRequiredService<ITotpCredentialRepository>()
            .CreateAsync(new NewTotpCredential(subjectId, secret, null, DateTime.UtcNow, null, null), default));
        return (subjectId, secret);
    }

    private async Task<T> WithCodesAsync<T>(Func<IRecoveryCodeService, Task<T>> use)
    {
        using var scope = Fixture.Services.CreateScope();
        return await use(scope.ServiceProvider.GetRequiredService<IRecoveryCodeService>());
    }

    private async Task<long> CodeRowsAsync(Guid subjectId)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<long>(
            "SELECT count(*) FROM recovery_codes WHERE subject_id = @subject", ("subject", subjectId));
    }
}
