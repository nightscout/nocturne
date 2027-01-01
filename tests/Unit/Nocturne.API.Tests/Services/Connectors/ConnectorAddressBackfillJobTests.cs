using System.Text.Json;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// A configuration saved before addresses were stored encrypted holds them in full in the
/// configuration, and the backfill moves each into the encrypted store as a save would.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorAddressBackfillJobTests : IDisposable
{
    private const string PathSecret = "AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI";
    private const string Url = $"https://mine.example/{PathSecret}/?token=synthetic-token";
    private const string RealtimeUrl = "http://live.example:8443";

    private static readonly DateTimeOffset StartedAt = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly TenantContext _tenant;
    private readonly CountingRepository _repository;
    private readonly ListLogger<ConnectorAddressBackfillJob> _logger = new();
    private readonly Mock<IConnectorCacheInvalidator> _invalidator = new();

    public ConnectorAddressBackfillJobTests()
    {
        _ = typeof(NightscoutConnectorConfiguration);

        _db = TestDbContextFactory.CreateSqlite();
        var tenantId = Guid.CreateVersion7();
        _tenant = new TenantContext(tenantId, "backfill", "Backfill", true, IsDemo: false);
        _dbContext = _db.CreateContext(tenantId);
        _dbContext.Tenants.Add(new TenantEntity { Id = tenantId, Slug = "backfill", DisplayName = "Backfill", IsActive = true });
        _dbContext.SaveChanges();
        _repository = new CountingRepository(_dbContext.AsFactory());
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task It_moves_each_plaintext_address_into_the_encrypted_store_and_leaves_the_shown_form()
    {
        await SeedAsync("nightscout", JsonSerializer.Serialize(new { url = Url, realtimeUrl = RealtimeUrl, maxCount = 7 }));
        await SeedAsync("dexcom", """{"server":"US"}""");

        var outcome = await RunAsync(new MarkingSecrets());

        outcome.Should().Be(JobOutcome.Done);
        var row = await RowAsync("nightscout");
        row.ConfigurationJson.Should().NotContain(PathSecret).And.NotContain("synthetic-token");
        var configuration = JsonDocument.Parse(row.ConfigurationJson).RootElement;
        configuration.GetProperty("url").GetString().Should().Be("mine.example/…");
        configuration.GetProperty("realtimeUrl").GetString().Should().Be("live.example:8443");
        configuration.GetProperty("maxCount").GetInt32().Should().Be(7);
        SecretMap.Parse(row.EncryptedAddressesJson).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["url"] = MarkingSecrets.Mark + Url,
            ["realtimeUrl"] = MarkingSecrets.Mark + RealtimeUrl,
        });
        (await RowAsync("dexcom")).ConfigurationJson.Should().Be("""{"server":"US"}""");
        _repository.Seals.Should().Be(1, "a configuration with no address has nothing to move");
        _invalidator.Verify(i => i.Invalidate("nightscout", _tenant.TenantId), Times.Once);
        _invalidator.VerifyNoOtherCalls();
        _logger.Text.Should().NotContain(text => text.Contains(PathSecret) || text.Contains("synthetic-token"));
    }

    [Fact]
    public async Task A_partially_encrypted_row_keeps_the_full_encrypted_address_and_seals_the_raw_legacy_one()
    {
        var stored = JsonSerializer.Serialize(new { url = "mine.example/…", realtimeUrl = RealtimeUrl });
        var encrypted = JsonSerializer.Serialize(new Dictionary<string, string> { ["url"] = MarkingSecrets.Mark + Url });
        await SeedAsync("nightscout", stored, encrypted);

        (await RunAsync(new MarkingSecrets())).Should().Be(JobOutcome.Done);

        var row = await RowAsync("nightscout");
        SecretMap.Parse(row.EncryptedAddressesJson).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["url"] = MarkingSecrets.Mark + Url,
            ["realtimeUrl"] = MarkingSecrets.Mark + RealtimeUrl,
        });
        row.ConfigurationJson.Should().NotContain(PathSecret);
    }

    [Fact]
    public async Task A_second_run_changes_nothing()
    {
        await SeedAsync("nightscout", JsonSerializer.Serialize(new { url = Url }));
        await RunAsync(new MarkingSecrets());
        var first = await RowAsync("nightscout");

        var outcome = await RunAsync(new MarkingSecrets());

        outcome.Should().Be(JobOutcome.Done);
        _repository.Seals.Should().Be(1);
        var second = await RowAsync("nightscout");
        second.ConfigurationJson.Should().Be(first.ConfigurationJson);
        second.EncryptedAddressesJson.Should().Be(first.EncryptedAddressesJson);
        _invalidator.Verify(i => i.Invalidate("nightscout", _tenant.TenantId), Times.Once);
    }

    [Fact]
    public async Task A_configuration_a_save_already_stored_is_left_as_it_is()
    {
        var encryption = new MarkingSecrets();
        var (configurationJson, encryptedAddressesJson) = ConnectorAddressStore.Seal(
            encryption, ConnectorAddresses.Of("nightscout"), JsonDocument.Parse(JsonSerializer.Serialize(new { url = Url })));
        await SeedAsync("nightscout", configurationJson, encryptedAddressesJson);

        (await RunAsync(encryption)).Should().Be(JobOutcome.Done);

        _repository.Seals.Should().Be(0);
        _invalidator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Without_encryption_a_row_with_a_hidden_address_is_left_while_the_job_waits_for_a_key()
    {
        var stored = JsonSerializer.Serialize(new { url = Url });
        await SeedAsync("nightscout", stored);

        var outcome = await RunAsync(new MarkingSecrets(configured: false));

        outcome.Should().Be(JobOutcome.Resume(null, StartedAt + ConnectorAddressBackfillJob.MissingKeyRetryAfter));
        var row = await RowAsync("nightscout");
        row.ConfigurationJson.Should().Be(stored);
        row.EncryptedAddressesJson.Should().BeNull();
        _logger.Warnings.Should().BeEmpty();
        _logger.Text.Should().NotContain(text => text.Contains(PathSecret) || text.Contains("synthetic-token"));
    }

    [Fact]
    public async Task A_plain_http_origin_is_encrypted_at_the_next_run_after_a_key_is_configured()
    {
        var configurationJson = JsonSerializer.Serialize(new { url = RealtimeUrl });
        await SeedAsync("nightscout", configurationJson);

        var pending = (await RunAsync(new MarkingSecrets(configured: false)))
            .Should().BeOfType<JobOutcome.Resumed>().Subject;
        pending.NextDueAt.Should().Be(StartedAt + TimeSpan.FromMinutes(1));
        var before = await RowAsync("nightscout");
        before.ConfigurationJson.Should().Be(configurationJson);
        before.EncryptedAddressesJson.Should().BeNull();
        _repository.Seals.Should().Be(0);
        _logger.Warnings.Should().BeEmpty();
        _invalidator.VerifyNoOtherCalls();

        var encryption = new MarkingSecrets();
        (await RunAsync(encryption, pending.NextDueAt)).Should().Be(JobOutcome.Done);

        var row = await RowAsync("nightscout");
        SecretMap.Parse(row.EncryptedAddressesJson)["url"].Should().Be(MarkingSecrets.Mark + RealtimeUrl);
        using var revealed = ConnectorAddressStore.Reveal(
            encryption, ConnectorAddresses.Of("nightscout"), row.ConfigurationJson, row.EncryptedAddressesJson, out var unreadable);
        revealed.RootElement.GetProperty("url").GetString().Should().Be(RealtimeUrl);
        unreadable.Should().BeEmpty();
        _invalidator.Verify(i => i.Invalidate("nightscout", _tenant.TenantId), Times.Once);
    }

    [Fact]
    public async Task Without_a_key_an_empty_tenant_stays_due_and_a_later_connector_is_encrypted_when_a_key_is_configured()
    {
        var pending = (await RunAsync(new MarkingSecrets(configured: false)))
            .Should().BeOfType<JobOutcome.Resumed>().Subject;
        pending.NextDueAt.Should().Be(StartedAt + TimeSpan.FromMinutes(1));
        await SeedAsync("nightscout", JsonSerializer.Serialize(new { url = RealtimeUrl }));

        var stillPending = (await RunAsync(new MarkingSecrets(configured: false), pending.NextDueAt))
            .Should().BeOfType<JobOutcome.Resumed>().Subject;
        stillPending.NextDueAt.Should().Be(pending.NextDueAt + TimeSpan.FromMinutes(1));
        (await RowAsync("nightscout")).EncryptedAddressesJson.Should().BeNull();

        (await RunAsync(new MarkingSecrets(), stillPending.NextDueAt)).Should().Be(JobOutcome.Done);
        SecretMap.Parse((await RowAsync("nightscout")).EncryptedAddressesJson)["url"]
            .Should().Be(MarkingSecrets.Mark + RealtimeUrl);
    }

    [Fact]
    public async Task A_row_whose_stored_address_does_not_decrypt_is_left_and_reported_and_the_job_comes_due_again()
    {
        var stored = JsonSerializer.Serialize(new { url = "mine.example/…", realtimeUrl = RealtimeUrl });
        var encrypted = JsonSerializer.Serialize(new Dictionary<string, string> { ["url"] = "not-a-ciphertext" });
        await SeedAsync("nightscout", stored, encrypted);

        var outcome = await RunAsync(new MarkingSecrets());

        outcome.Should().Be(JobOutcome.Resume(null, StartedAt + ConnectorAddressBackfillJob.RetryAfter));
        var row = await RowAsync("nightscout");
        row.ConfigurationJson.Should().Be(stored);
        row.EncryptedAddressesJson.Should().Be(encrypted);
        _logger.WarningEvents.Should().ContainSingle().Which.Properties.Should()
            .Contain("ConnectorName", "nightscout").And.Contain("TenantId", _tenant.TenantId);
    }

    [Fact]
    public async Task A_row_turned_on_between_the_read_and_the_write_is_left_and_sealed_when_the_job_comes_due_again()
    {
        await SeedAsync("nightscout", JsonSerializer.Serialize(new { url = Url }));
        _repository.BeforeSeal = () => _repository.SetActiveAsync("nightscout", true, "owner", CancellationToken.None);

        var outcome = await RunAsync(new MarkingSecrets());

        outcome.Should().Be(JobOutcome.Resume(null, StartedAt + ConnectorAddressBackfillJob.RetryAfter));
        var toggled = await RowAsync("nightscout");
        toggled.ConfigurationJson.Should().Contain(PathSecret);
        toggled.EncryptedAddressesJson.Should().BeNull();

        _repository.BeforeSeal = null;
        (await RunAsync(new MarkingSecrets())).Should().Be(JobOutcome.Done);

        var row = await RowAsync("nightscout");
        row.ConfigurationJson.Should().NotContain(PathSecret);
        ConnectorEnabledKey.IsEnabled(row.ConfigurationJson).Should().BeTrue();
        SecretMap.Parse(row.EncryptedAddressesJson)["url"].Should().Be(MarkingSecrets.Mark + Url);
    }

    [Fact]
    public async Task An_address_that_was_sealed_by_a_write_that_failed_empties_the_caches()
    {
        await SeedAsync("nightscout", JsonSerializer.Serialize(new { url = Url }));
        _repository.AfterSeal = () => throw new TransientFault();

        var run = () => RunAsync(new MarkingSecrets());

        await run.Should().ThrowAsync<TransientFault>();
        (await RowAsync("nightscout")).ConfigurationJson.Should().NotContain(PathSecret);
        _invalidator.Verify(i => i.Invalidate("nightscout", _tenant.TenantId), Times.Once);
    }

    [Fact]
    public void The_connector_infrastructure_schedules_it()
    {
        new ServiceCollection().AddConnectorInfrastructure(new ConfigurationBuilder().Build())
            .Should().ContainSingle(d => d.ServiceType == typeof(IScheduledJob)
                && d.ImplementationType == typeof(ConnectorAddressBackfillJob));
    }

    [Fact]
    public void Its_name_enrols_tenants_separately_from_the_finished_v1_job()
    {
        new ConnectorAddressBackfillJob(_logger).Name.Should().Be("connector-address-encryption-backfill-v2");
    }

    private async Task<JobOutcome> RunAsync(ISecretEncryptionService encryption, DateTimeOffset? startedAt = null)
    {
        await using var provider = new ServiceCollection()
            .AddSingleton<IConnectorConfigurationRepository>(_repository)
            .AddSingleton(encryption)
            .AddSingleton(_invalidator.Object)
            .BuildServiceProvider();
        return await new ConnectorAddressBackfillJob(_logger)
            .RunAsync(new JobRun(_tenant, null, 0, provider, startedAt ?? StartedAt), CancellationToken.None);
    }

    private async Task SeedAsync(string connectorName, string configurationJson, string? encryptedAddressesJson = null)
    {
        _dbContext.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant.TenantId,
            ConnectorName = connectorName,
            ConfigurationJson = configurationJson,
            EncryptedAddressesJson = encryptedAddressesJson,
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
    }

    private Task<ConnectorConfigurationEntity> RowAsync(string connectorName) =>
        _dbContext.ConnectorConfigurations.AsNoTracking().SingleAsync(c => c.ConnectorName == connectorName);

    private sealed class CountingRepository(INocturneDbContextFactory contexts) : ConnectorConfigurationRepository(contexts, time: TimeProvider.System)
    {
        public int Seals { get; private set; }

        public Func<Task>? BeforeSeal { get; set; }

        public Action? AfterSeal { get; set; }

        public override async Task<bool> SealAddressesAsync(
            string connectorName, string readConfigurationJson, string configurationJson, string encryptedAddressesJson,
            CancellationToken ct)
        {
            if (BeforeSeal is not null)
                await BeforeSeal();
            var sealedRow = await base.SealAddressesAsync(connectorName, readConfigurationJson, configurationJson, encryptedAddressesJson, ct);
            if (sealedRow)
                Seals++;
            AfterSeal?.Invoke();
            return sealedRow;
        }
    }
}
