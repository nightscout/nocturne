using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Nocturne.API.Authorization;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data;
using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

[Trait("Category", "Unit")]
public class SqliteWebAppFactoryBaseTests(AuthenticationTestFactory factory)
    : IClassFixture<AuthenticationTestFactory>
{
    [Fact]
    public async Task AContextReadsWhileAnotherContextHoldsAnOpenStatement()
    {
        var pool = factory.Services.GetRequiredService<IDbContextFactory<NocturneDbContext>>();

        await using var reading = await pool.CreateDbContextAsync();
        await reading.Database.OpenConnectionAsync();
        await using var command = reading.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT id FROM tenants UNION ALL SELECT id FROM subjects";
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();

        await using var other = await pool.CreateDbContextAsync();

        (await other.Tenants.CountAsync()).Should().Be(1);
    }

    /// <summary>Both keys are read from <c>builder.Configuration</c> while the services are registered.</summary>
    [Fact]
    public void TheInstanceKeyReachesTheServicesRegisteredBeforeTheHostIsBuilt()
    {
        var instanceKey = Encoding.UTF8.GetBytes(AuthenticationTestFactory.ApiSecret);
        var id = Guid.NewGuid();

        var bearer = factory.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);
        bearer.TokenValidationParameters.IssuerSigningKey.Should().BeOfType<SymmetricSecurityKey>()
            .Which.Key.Should().Equal(instanceKey);
        factory.Services.GetRequiredService<IAuditEntityIdKey>().Of("entry", id)
            .Should().Be(new AuditEntityIdKey(instanceKey).Of("entry", id));
    }
}
