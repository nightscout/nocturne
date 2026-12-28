using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.InMemory.Storage.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.Tests.Shared.Infrastructure;

public static class TestDbContextFactory
{
    /// <param name="interceptors">Interceptors the behaviour under test depends on, e.g.
    /// <c>MutationAuditInterceptor</c> for anything reading the soft-delete attribution flag.</param>
    public static NocturneDbContext CreateInMemoryContext(
        string? databaseName = null, params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(databaseName ?? $"nocturne_tests_{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(interceptors)
            .EnableSensitiveDataLogging()
            .Options;

        var context = new NocturneDbContext(options);
        context.Database.EnsureCreated();
        return context;
    }

    /// <summary>
    /// A factory over the named InMemory database, for a service that opens a context per operation
    /// and a test that seeds and reads the same store; each context is pinned to <paramref name="tenantId"/>
    /// (<see cref="Guid.Empty"/> by default, never unpinned).
    /// </summary>
    public static TestNocturneDbContextFactory ForInMemoryDatabase(string databaseName, Guid tenantId = default)
    {
        var seed = CreateInMemoryContext(databaseName);
        seed.TenantId = tenantId;
        return new TestNocturneDbContextFactory(seed);
    }

    /// <summary>
    /// A factory handing out a fresh context over <paramref name="options"/> per call, pinned to
    /// <paramref name="tenantId"/> (<see cref="Guid.Empty"/> by default, never unpinned).
    /// </summary>
    public static TestNocturneDbContextFactory ForOptions(
        DbContextOptions<NocturneDbContext> options, Guid tenantId = default) =>
        new(new NocturneDbContext(options) { TenantId = tenantId });

    /// <summary>
    /// Creates an empty SQLite-backed schema with no tenant seeded; contexts it creates carry
    /// <see cref="Guid.Empty"/> as their tenant id. Use when the test seeds its own rows, or none.
    /// </summary>
    public static SqliteTestDatabase CreateSqlite() => new(tenantId: null, tenantSlug: null);

    /// <summary>
    /// <see cref="CreateSqlite"/> over a shared-cache in-memory database that gives every context its own
    /// connection, for a service that reads on several threads at once: a <see cref="SqliteConnection"/> is
    /// not safe for concurrent use. <see cref="SqliteTestDatabase.Connection"/> is only the connection that
    /// keeps the database alive.
    /// </summary>
    public static SqliteTestDatabase CreateSqliteSharedCache() => new(tenantId: null, tenantSlug: null, sharedCache: true);

    /// <summary>
    /// Creates a SQLite-backed schema with one tenant row, so inserts that carry a
    /// <c>tenant_id</c> foreign key succeed.
    /// </summary>
    /// <param name="interceptors">Interceptors the behaviour under test depends on, e.g.
    /// <c>MutationAuditInterceptor</c> for anything reading the soft-delete attribution flag.</param>
    public static SqliteTestDatabase CreateSqliteWithTenant(
        Guid tenantId, string tenantSlug = "test", params IInterceptor[] interceptors) =>
        new(tenantId, tenantSlug, null, interceptors: interceptors);

    /// <param name="configure">Provider services the query under test needs replaced, e.g. a
    /// translator SQLite lacks.</param>
    public static SqliteTestDatabase CreateSqliteWithTenant(
        Guid tenantId,
        Action<DbContextOptionsBuilder<NocturneDbContext>> configure,
        params IInterceptor[] interceptors) =>
        new(tenantId, "test", configure, interceptors: interceptors);
}

/// <summary>
/// An open SQLite in-memory connection and the <see cref="NocturneDbContext"/> options bound
/// to it, or, for <see cref="TestDbContextFactory.CreateSqliteSharedCache"/>, to the shared-cache
/// database it keeps alive. The schema only lives as long as the connection, so the owning fixture
/// must dispose this after the test.
/// </summary>
public sealed class SqliteTestDatabase : IDisposable
{
    internal SqliteTestDatabase(
        Guid? tenantId,
        string? tenantSlug,
        Action<DbContextOptionsBuilder<NocturneDbContext>>? configure = null,
        bool sharedCache = false,
        params IInterceptor[] interceptors)
    {
        TenantId = tenantId ?? Guid.Empty;

        Connection = new SqliteConnection(
            sharedCache ? $"Data Source=file:{Guid.NewGuid():N}?mode=memory&cache=shared;Pooling=False" : "DataSource=:memory:");
        Connection.Open();
        SqliteNpgsqlCompat.Define(Connection);

        var builder = new DbContextOptionsBuilder<NocturneDbContext>();
        if (sharedCache)
            builder.UseSqlite(Connection.ConnectionString);
        else
            builder.UseSqlite(Connection);
        builder
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .AddInterceptors(interceptors)
            .EnableSensitiveDataLogging();
        SqliteNpgsqlCompat.Apply(builder);
        configure?.Invoke(builder);
        Options = builder.Options;

        ContextFactory = new PooledContextFactory(this);

        using var seed = CreateContext();
        if (SchemaTemplates.For(configure) is { } template)
        {
            template.CopyInto(Connection);
        }
        else
        {
            seed.Database.EnsureCreated();
        }

        if (tenantSlug is null)
        {
            return;
        }

        seed.Tenants.Add(new TenantEntity { Id = TenantId, Slug = tenantSlug });
        seed.SaveChanges();
    }

    public SqliteConnection Connection { get; }

    public DbContextOptions<NocturneDbContext> Options { get; }

    public Guid TenantId { get; }

    /// <summary>
    /// Stands in for the registered context pool, for services that take
    /// <see cref="IDbContextFactory{TContext}"/> rather than an injected context. Every call hands
    /// out a fresh context over the same database, pinned to <see cref="TenantId"/>.
    /// </summary>
    public IDbContextFactory<NocturneDbContext> ContextFactory { get; }

    public NocturneDbContext CreateContext() => CreateContext(TenantId);

    public NocturneDbContext CreateContext(Guid tenantId) =>
        new(Options) { TenantId = tenantId, Clock = Clock };

    /// <summary>
    /// The clock every context this database creates stamps rows from, the system clock unless
    /// <see cref="WithClock"/> replaced it.
    /// </summary>
    public TimeProvider Clock { get; private set; } = TimeProvider.System;

    /// <summary>
    /// Makes every context created from here on stamp rows from <paramref name="clock"/>, so a service
    /// on that clock and the stamps it compares read one time.
    /// </summary>
    public SqliteTestDatabase WithClock(TimeProvider clock)
    {
        Clock = clock;
        return this;
    }

    /// <summary>
    /// Registers this database the way the request pipeline resolves it: <see cref="ContextFactory"/>
    /// as the context pool and behind <c>INocturneDbContextFactory</c>, every context over the same
    /// database, and the subject repository the authentication pipeline reads through, with no
    /// account link route (<see cref="AccountLinkRoutes.Off"/>), on <see cref="Clock"/> unless the
    /// services already hold a clock.
    /// </summary>
    public IServiceCollection AddToServices(IServiceCollection services)
    {
        services.AddSingleton(AccountLinkRoutes.Off);
        services.AddSingleton(ContextFactory);
        services.AddSingleton(ContextFactory.AsNocturneFactory());
        services.TryAddSingleton(Clock);
        services.AddTransient<ISubjectRepository, SubjectRepository>();
        services.AddTransient<ITenantRepository, TenantRepository>();
        services.AddTransient<ITenantMembershipRepository, TenantMembershipRepository>();
        services.AddTransient<IRoleRepository, RoleRepository>();
        services.AddTransient<IOidcProviderRepository, OidcProviderRepository>();
        return services;
    }

    /// <summary>
    /// Adds a further tenant row, for tests that assert one tenant cannot reach another's or that
    /// read the active tenants.
    /// </summary>
    public SqliteTestDatabase SeedTenant(Guid tenantId, string slug, bool isActive = true)
    {
        using var db = CreateContext();
        db.Tenants.Add(new TenantEntity { Id = tenantId, Slug = slug, IsActive = isActive });
        db.SaveChanges();
        return this;
    }

    public void Dispose() => Connection.Dispose();

    /// <summary>
    /// The <see cref="SqliteSchemaTemplate"/> a database's schema is copied from. A <c>configure</c>
    /// callback may replace provider services, so a single static method gets a template built
    /// with it, and one that reads changeable static state is cached as of its first call. Any
    /// other delegate, a closure or a multicast one, may configure differently per call, so it
    /// still builds its own schema.
    /// </summary>
    private static class SchemaTemplates
    {
        private static readonly SqliteSchemaTemplate Default = Build(configure: null);

        private static readonly ConcurrentDictionary<MethodInfo, SqliteSchemaTemplate> Configured = new();

        public static SqliteSchemaTemplate? For(Action<DbContextOptionsBuilder<NocturneDbContext>>? configure) =>
            configure switch
            {
                null => Default,
                { Target: null, HasSingleTarget: true } =>
                    Configured.GetOrAdd(configure.Method, _ => Build(configure)),
                _ => null,
            };

        private static SqliteSchemaTemplate Build(Action<DbContextOptionsBuilder<NocturneDbContext>>? configure) =>
            new(connection =>
            {
                var builder = new DbContextOptionsBuilder<NocturneDbContext>()
                    .UseSqlite(connection)
                    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
                configure?.Invoke(builder);
                return new NocturneDbContext(builder.Options);
            });
    }

    private sealed class PooledContextFactory(SqliteTestDatabase db)
        : IDbContextFactory<NocturneDbContext>
    {
        public NocturneDbContext CreateDbContext() => db.CreateContext();

        public Task<NocturneDbContext> CreateDbContextAsync(CancellationToken ct = default) =>
            Task.FromResult(CreateDbContext());
    }
}
