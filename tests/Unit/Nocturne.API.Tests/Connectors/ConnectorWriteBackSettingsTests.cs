using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Nocturne.Core.Models.Services;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// The write-back settings are the tenant's stored row bound over the instance's settings, read with
/// no secret and no health write.
/// </summary>
public class ConnectorWriteBackSettingsTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    [Theory]
    [InlineData("{\"writeBackEnabled\":true}", false, true, true)]
    [InlineData("{\"writeBackEnabled\":false}", true, true, false)]
    [InlineData("{}", true, true, true)]
    [InlineData("{\"enabled\":false}", false, false, false)]
    [InlineData("{\"enabled\":true}", false, true, false)]
    public async Task TheStoredRowIsBoundOverTheInstanceSettings(
        string stored, bool instanceWriteBack, bool enabled, bool writeBack)
    {
        var settings = await SettingsAsync("nightscout", stored, instanceWriteBack);

        settings.Should().Be(new ConnectorWriteBackSettings(enabled, writeBack));
    }

    [Fact]
    public async Task ARowWithoutAnEnabledKey_FollowsTheInstanceSetting()
    {
        var settings = await SettingsAsync("nightscout", "{}", false, instanceEnabled: false);

        settings.Should().Be(new ConnectorWriteBackSettings(false, false));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    public async Task ARowThatIsNotAnObject_ReadsAsDisabled(string stored)
    {
        var settings = await SettingsAsync("nightscout", stored, true);

        settings.Should().Be(new ConnectorWriteBackSettings(false, true));
    }

    [Fact]
    public async Task ATenantWithNoRow_HasNoSettings_WhateverTheInstanceSays()
    {
        (await SettingsAsync(null, null, true)).Should().BeNull();
    }

    [Fact]
    public async Task TheConnectorNameIsMatchedWithoutCase()
    {
        var settings = await SettingsAsync("nightscout", "{\"writeBackEnabled\":true}", false, lookup: "NightScout");

        settings!.WriteBackEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task AConnectorWithNoWriteBack_ReportsItOff()
    {
        var settings = await SettingsAsync("glooko", "{}", false);

        settings.Should().Be(new ConnectorWriteBackSettings(true, false));
    }

    private static async Task<ConnectorWriteBackSettings?> SettingsAsync(
        string? connector, string? stored, bool instanceWriteBack, string? lookup = null, bool instanceEnabled = true)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        using var context = db.CreateContext(TenantId);
        context.Tenants.Add(new TenantEntity { Id = TenantId, Slug = "tenant", DisplayName = "Tenant", IsActive = true });
        await context.SaveChangesAsync();
        var repository = new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System);
        if (connector is not null && stored is not null)
        {
            await repository.SaveConfigurationAsync(connector, stored, null, null, CancellationToken.None);
            if (!stored.StartsWith('{'))
            {
                (await context.ConnectorConfigurations.SingleAsync()).ConfigurationJson = stored;
                await context.SaveChangesAsync();
            }
        }
        var values = new Dictionary<string, string?>();
        if (instanceWriteBack)
            values["Connectors:Nightscout:WriteBackEnabled"] = "true";
        if (!instanceEnabled)
            values["Connectors:Nightscout:Enabled"] = "false";
        var instance = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var service = ConnectorHistoryReachTests.ConfigurationService(context, repository, instance);

        return await service.GetWriteBackSettingsAsync(lookup ?? connector ?? "nightscout");
    }
}
