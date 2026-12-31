using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>The configuration AAPS 4.0 wrote to a Nightscout that Nocturne follows, read back as a history.</summary>
[Collection(ApiIntegrationShards.Eleven)]
[Trait("Category", "Integration")]
public sealed class AapsSettingsNightscoutIntegrationTests(
    ApiIntegrationTestFixture fixture, PinnedWriteBackFingerprintNightscout nightscout, ITestOutputHelper output)
    : WriteBackNightscoutTestBase<PinnedWriteBackFingerprintNightscout>(fixture, nightscout, output)
{
    [Fact]
    public async Task Each_configuration_is_recorded_once_and_no_settings_document_is_copied()
    {
        await UseSecretAsync(Nightscout.AccessToken!);
        await WriteAsync("aaps_clientcontrol_key_phone", "a pairing secret");
        await WriteAsync("aaps", Signed(-3, "4.0.0"));

        await SyncAsync();
        await SyncAsync();
        await WriteAsync("aaps", Signed(-1, "4.0.1"));
        await SyncAsync();

        (await HistoryAsync()).Should().Equal(("4.0.0", _at.AddHours(-3)), ("4.0.1", _at.AddHours(-1)));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Settings.IgnoreQueryFilters().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_sync_with_no_access_token_or_one_the_site_does_not_know_still_succeeds()
    {
        await WriteAsync("aaps", Signed(-3, "4.0.0"));

        await SyncAsync();
        await UseUrlAsync($"{_upstream.Url}/?token=nobody-0123456789abcdef");
        await SyncAsync();

        (await HistoryAsync()).Should().BeEmpty();

        await UseUrlAsync($"{_upstream.Url}/?token={Nightscout.AccessToken}");
        await SyncAsync();

        (await HistoryAsync()).Should().Equal(("4.0.0", _at.AddHours(-3)));
    }

    [Fact]
    public async Task The_connection_says_what_the_connector_needs_until_a_token_reads_the_settings()
    {
        (await NotPermittedAsync()).Should().BeNull("no AAPS 4 uploads to the site yet");

        await WriteAsync("aaps", Signed(-3, "4.0.0"));
        await Nightscout.InsertAsync("devicestatus", new JsonObject
        {
            ["app"] = "AAPS",
            ["created_at"] = Iso(_at),
            ["pump"] = new JsonObject { ["extended"] = new JsonObject { ["Version"] = "4.0.0" } },
        });
        (await NotPermittedAsync()).Should().Be(AapsSettingsNotPermitted.NoToken);

        await UseUrlAsync($"{_upstream.Url}/?token=nobody-0123456789abcdef");
        (await NotPermittedAsync()).Should().Be(AapsSettingsNotPermitted.TokenRefused);

        await UseUrlAsync($"{_upstream.Url}/?token={Nightscout.AccessToken}");
        (await NotPermittedAsync()).Should().BeNull();
    }

    private async Task<AapsSettingsNotPermitted?> NotPermittedAsync()
    {
        await SyncAsync();
        return ConnectorAapsSettings.FromStored(
            await _state.VendorAsync(DataSources.NightscoutConnector, ConnectorAapsSettings.VendorStateKey))?.NotPermitted;
    }

    [Fact]
    public async Task A_deleted_document_is_no_configuration()
    {
        await UseSecretAsync(Nightscout.AccessToken!);
        await WriteAsync("aaps", Signed(-3, "4.0.0"));
        using (var client = SettingsClient())
            (await client.DeleteAsync("/api/v3/settings/aaps")).EnsureSuccessStatusCode();

        await SyncAsync();

        (await HistoryAsync()).Should().BeEmpty();
    }

    private async Task UseSecretAsync(string secret)
    {
        await using var scope = OpenScope();
        await scope.ServiceProvider.GetRequiredService<IConnectorConfigurationService>()
            .SaveSecretsAsync(Connector, new() { ["apiSecret"] = secret }, null, null);
    }

    private async Task UseUrlAsync(string url)
    {
        await using var scope = OpenScope();
        await scope.ServiceProvider.GetRequiredService<IConnectorConfigurationService>()
            .SaveConfigurationAsync(Connector, JsonSerializer.SerializeToDocument(new { enabled = true, url }));
    }

    private string Signed(int hour, string version) => JsonSerializer.Serialize(new
    {
        signedAt = _at.AddHours(hour).ToUnixTimeMilliseconds(),
        runningConfig = new { version, pump = "Dana-i", syncedPrefs = new { active_plugin_aps = "OpenAPSSMBPlugin" } },
    });

    private HttpClient SettingsClient() => new()
    {
        BaseAddress = new Uri(Nightscout.BaseUrl),
        DefaultRequestHeaders = { Authorization = new AuthenticationHeaderValue("Bearer", Nightscout.JwtToken) },
    };

    private async Task WriteAsync(string identifier, string signed)
    {
        using var client = SettingsClient();
        using var response = await client.PutAsJsonAsync($"/api/v3/settings/{identifier}", new JsonObject
        {
            ["date"] = _at.ToUnixTimeMilliseconds(),
            ["app"] = "AAPS",
            ["signed"] = signed,
        });
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<IEnumerable<(string Version, DateTimeOffset At)>> HistoryAsync()
    {
        var from = Uri.EscapeDataString(_at.AddHours(-12).ToString("O"));
        var history = await AuthenticatedClient.GetFromJsonAsync<JsonObject>($"/api/v4/profile/aid-configurations?from={from}");
        return history!["configurations"]!.AsArray()
            .Select(c => ((string)c!["version"]!, DateTimeOffset.FromUnixTimeMilliseconds((long)c["mills"]!)));
    }
}
