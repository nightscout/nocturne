using Nocturne.Tests.Shared.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Cache.Abstractions;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Runs the real <c>Program.cs</c> pipeline over a SQLite in-memory store. The schema is built
/// from the model rather than the migrations, which carry PostgreSQL-specific SQL.
/// </summary>
public abstract class SqliteWebAppFactoryBase<TEntryPoint> : WebApplicationFactory<TEntryPoint>
    where TEntryPoint : class
{
    private SqliteConnection? _connection;

    /// <summary>
    /// Holds the factory's in-memory database open for the factory's lifetime. Every context opens a
    /// connection of its own to that database: SQLite cannot run statements of several contexts on
    /// one connection at once, and the pipeline runs fire-and-forget writes beside the next request.
    /// </summary>
    public SqliteConnection Connection => _connection
        ?? throw new InvalidOperationException("Factory not initialized");

    protected abstract string InstanceKey { get; }

    /// <summary>
    /// SHA-1 of the API secret to store on the seeded tenant, or null for a tenant with no
    /// API secret configured.
    /// </summary>
    protected virtual string? ApiSecretHash => null;

    // Force minimal hosting path — without this override, WebApplicationFactory discovers
    // the global Program.CreateHostBuilder (used by NSwag) and uses NSwagStartup instead
    // of the real Program.cs pipeline, resulting in zero mapped endpoints.
    protected override IHostBuilder? CreateHostBuilder() => null;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = $"nocturne-tests-{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
        _connection = new SqliteConnection(connectionString);
        _connection.Open();

        var configuration = new Dictionary<string, string?>
        {
            ["Environment"] = "Testing",
            ["Features:EnableExternalConnectors"] = "false",
            ["Features:EnableRealTimeNotifications"] = "false",
            ["ConnectionStrings:DefaultConnection"] = "Data Source=:memory:",
            ["Logging:LogLevel:Default"] = "Error",
            ["Logging:LogLevel:Microsoft"] = "Error",
            ["Logging:LogLevel:System"] = "Error",
            ["INSTANCE_KEY"] = InstanceKey,
        };
        // App configuration applies when the host is built, after Program.cs read
        // builder.Configuration to register its services. A setting is there from the start, but
        // clearing the sources drops it, so each value is given both ways.
        foreach (var (key, value) in configuration)
            builder.UseSetting(key, value);
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.Sources.Clear();
            config.AddInMemoryCollection(configuration);
        });

        builder.ConfigureServices(services =>
        {
            RemoveDbContextRegistrations(services);
            RemoveService<ICacheService>(services);

            var options = SqliteNpgsqlCompat.Apply(
                    new DbContextOptionsBuilder<NocturneDbContext>()
                        .UseSqlite(connectionString)
                        .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)))
                .Options;
            var mockFactory = new Mock<IDbContextFactory<NocturneDbContext>>();
            mockFactory.Setup(f => f.CreateDbContext()).Returns(() => new NocturneDbContext(options));
            mockFactory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => mockFactory.Object.CreateDbContext());
            services.AddSingleton(mockFactory.Object);
            services.AddScoped<INocturneDbContextFactory>(sp =>
                new AccessorPinnedContextFactory(mockFactory.Object, sp.GetService<ITenantAccessor>()));

            ConfigureTestServices(services);

            // Required by the global ReadAccessAuditFilter, which the real pipeline registers
            // alongside the PostgreSQL infrastructure this factory bypasses.
            services.AddSingleton<ITenantAuditConfigCache, TenantAuditConfigCache>();

            var sp = services.BuildServiceProvider();
            using var scope = sp.CreateScope();
            using var db = scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync().AsTask().GetAwaiter().GetResult();
            db.Database.EnsureCreated();
            TestDatabaseSeeder.Seed(db, ApiSecretHash);

            RemoveHostedServices(services);
        });

        builder.UseEnvironment("Testing");
        builder.ConfigureLogging(ConfigureTestLogging);
    }

    /// <summary>Registers whatever the suite stubs out.</summary>
    protected abstract void ConfigureTestServices(IServiceCollection services);

    protected virtual void ConfigureTestLogging(ILoggingBuilder logging)
    {
        logging.ClearProviders();
        logging.SetMinimumLevel(LogLevel.Warning);
    }

    protected static void RemoveService<T>(IServiceCollection services)
    {
        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(T)).ToList())
        {
            services.Remove(descriptor);
        }
    }

    private static void RemoveDbContextRegistrations(IServiceCollection services)
    {
        var descriptors = services
            .Where(d => d.ServiceType.Name.Contains("DbContext")
                || d.ServiceType.Name.Contains("Migration")
                || d.ServiceType.Name.Contains("Database"))
            .ToList();
        foreach (var descriptor in descriptors)
        {
            services.Remove(descriptor);
        }
    }

    private static void RemoveHostedServices(IServiceCollection services)
    {
        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)).ToList())
        {
            services.Remove(descriptor);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && _connection is { } connection)
        {
            _connection = null;
            // Pooled connections would otherwise hold the in-memory database open after the factory.
            SqliteConnection.ClearPool(connection);
            connection.Dispose();
        }
    }
}

/// <summary>
/// Test-only <see cref="INocturneDbContextFactory"/> that creates tenant-scoped contexts
/// from the shared <see cref="IDbContextFactory{NocturneDbContext}"/> mock.
/// </summary>
file sealed class AccessorPinnedContextFactory(
    IDbContextFactory<NocturneDbContext> pool,
    ITenantAccessor? tenantAccessor) : SingleReaderDbContextFactory
{
    public override async ValueTask<NocturneDbContext> CreateAsync(CancellationToken ct = default)
    {
        var ctx = await pool.CreateDbContextAsync(ct);
        if (tenantAccessor?.IsResolved == true)
            ctx.TenantId = tenantAccessor.TenantId;
        return ctx;
    }
}
