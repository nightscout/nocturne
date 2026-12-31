using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>
/// One PostgreSQL container per test process, set up with the production role bootstrap
/// (<c>docs/postgres/container-init/00-init.sh</c>: non-superuser <c>nocturne_migrator</c> and
/// <c>nocturne_app</c>, so FORCE ROW LEVEL SECURITY binds as it does in production), from which
/// each fixture takes a database of its own.
/// </summary>
/// <remarks>
/// <para>
/// Every fixture used to start its own container and run the whole migration chain in it. Here the
/// chain runs once, into a template database, and <see cref="CreateMigratedDatabaseAsync"/> clones
/// it with <c>CREATE DATABASE … TEMPLATE</c>, a file copy. <see cref="CreateEmptyDatabaseAsync"/>
/// clones the bootstrapped but unmigrated database instead, for tests that migrate step by step.
/// </para>
/// <para>
/// A migration test seeds at the migration before the one it tests, most of the way along the
/// chain. <see cref="CreateDatabaseAtMigrationAsync"/> clones the nearest checkpoint at or below
/// that migration and migrates the rest of the way. Checkpoint <c>k</c> holds the first
/// <c>k × </c><see cref="CheckpointInterval"/> migrations and is built once per process, on first
/// use, by cloning checkpoint <c>k − 1</c> and migrating forward. The fully migrated template is
/// built apart from the checkpoints, through the API's own migration path.
/// </para>
/// <para>
/// The container runs with durability off on a tmpfs data directory, like the e2e stack: nothing
/// in it outlives the process. Testcontainers' reaper removes it when the process exits.
/// </para>
/// <para>
/// With <see cref="ServerVariable"/> set, the process starts no container and works on that server
/// instead, which every test process on the machine may share; see <see cref="ExternalServer"/>.
/// </para>
/// </remarks>
public static class SharedPostgres
{
    /// <summary>
    /// Names the variable holding a superuser connection string to an existing PostgreSQL 17 server
    /// kept for tests (<c>scripts/test-gate.sh</c> starts one). Unset, the process starts its own
    /// container.
    /// </summary>
    public const string ServerVariable = "NOCTURNE_TEST_PG";

    /// <summary>
    /// The planner setting the shipped PostgreSQL runs with, which every database of this class gets, so a
    /// plan test sees the plan an installation runs. No test plans at PostgreSQL's default of 4, which an
    /// external database may keep: a second run of every plan test is not worth its time. It is set on each database and not on the server, so it
    /// also holds on a server that was started before or by someone else.
    /// </summary>
    public const string RandomPageCost = "1.1";

    /// <summary>PostgreSQL's identifier limit; a longer database name is silently truncated.</summary>
    private const int MaxIdentifierBytes = 63;

    private const string EmptyTemplate = "nocturne_empty";
    private const string MigratedTemplate = "nocturne_migrated";
    private const string SuperPassword = "shared-postgres-test-only";
    private const string MigratorPassword = "shared-migrator-test-only";
    private const string AppPassword = "shared-app-test-only";
    private const string WebPassword = "shared-web-test-only";

    /// <summary>
    /// Migrations between checkpoints. A shorter interval adds a file copy, taken under
    /// <see cref="CloneLock"/>, to the walk up the chain for each checkpoint; a longer one leaves
    /// more of the chain for each request to migrate on its own clone.
    /// </summary>
    private const int CheckpointInterval = 25;

    private static readonly Lazy<string[]> Migrations = new(ReadMigrations, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<Task<Server>> Instance = new(StartAsync, LazyThreadSafetyMode.ExecutionAndPublication);

    // Postgres refuses to copy a template another session is connected to, and CREATE DATABASE
    // itself holds the template, so clones are taken one at a time.
    private static readonly SemaphoreSlim CloneLock = new(1, 1);

    /// <summary>A fresh database holding the full migrated schema and the startup reconcilers' output.</summary>
    public static async Task<TestDatabase> CreateMigratedDatabaseAsync(string prefix)
    {
        var server = await Instance.Value;
        await server.MigratedTemplateReady;
        return await server.CloneAsync(server.MigratedTemplateName, prefix);
    }

    /// <summary>A fresh database with the roles and grants the bootstrap applies, and no schema.</summary>
    public static async Task<TestDatabase> CreateEmptyDatabaseAsync(string prefix)
    {
        var server = await Instance.Value;
        return await server.CloneAsync(server.EmptyTemplateName, prefix);
    }

    /// <summary>
    /// A fresh database migrated up to and including <paramref name="migration"/>, as a test's own
    /// <see cref="IMigrator"/> with <see cref="TenantConnectionInterceptor"/> would leave it, and
    /// without the startup reconcilers' output.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="migration"/> is not in the chain.</exception>
    public static async Task<TestDatabase> CreateDatabaseAtMigrationAsync(string migration, string prefix)
    {
        var applied = Array.IndexOf(Migrations.Value, migration) + 1;
        if (applied == 0)
        {
            throw new ArgumentException($"{migration} is not a migration of {nameof(NocturneDbContext)}.", nameof(migration));
        }

        var server = await Instance.Value;
        var database = await server.CloneAsync(await server.CheckpointAsync(applied / CheckpointInterval), prefix);
        if (applied % CheckpointInterval != 0)
        {
            await MigrateAsync(database.MigratorConnectionString, migration);
        }

        return database;
    }

    private static string[] ReadMigrations()
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(npgsql => npgsql.UseNocturneMigrations())
            .Options);
        return [.. context.Database.GetMigrations()];
    }

    /// <remarks>
    /// The command timeout is the production migrator's (<c>CreateMigratorContext</c>): a checkpoint
    /// every migration fixture depends on should not fail on a loaded machine's 30-second default.
    /// </remarks>
    private static async Task MigrateAsync(string migratorConnectionString, string migration)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(migratorConnectionString, npgsql => npgsql
                .CommandTimeout((int)TimeSpan.FromHours(1).TotalSeconds)
                .UseNocturneMigrations())
            .AddInterceptors(new TenantConnectionInterceptor())
            .Options;
        await using var context = new NocturneDbContext(options);
        await context.GetService<IMigrator>().MigrateAsync(migration);
    }

    private static async Task<Server> StartAsync()
    {
        var external = Environment.GetEnvironmentVariable(ServerVariable);
        var server = string.IsNullOrWhiteSpace(external)
            ? await StartContainerAsync()
            : await ExternalServer.StartAsync(external);
        server.MigratedTemplateReady = server.BuildMigratedTemplateAsync();
        return server;
    }

    private static async Task<Server> StartContainerAsync()
    {
        var container = new PostgreSqlBuilder(TestImages.Postgres)
            .WithDatabase(EmptyTemplate)
            .WithUsername("postgres")
            .WithPassword(SuperPassword)
            .WithEnvironment("NOCTURNE_MIGRATOR_PASSWORD", MigratorPassword)
            .WithEnvironment("NOCTURNE_APP_PASSWORD", AppPassword)
            .WithEnvironment("NOCTURNE_WEB_PASSWORD", WebPassword)
            .WithBindMount(RepositoryFile("docs/postgres/container-init/00-init.sh"), "/docker-entrypoint-initdb.d/00-init.sh")
            .WithTmpfsMount("/var/lib/postgresql/data")
            .WithCommand(
                "-c", "fsync=off", "-c", "synchronous_commit=off", "-c", "full_page_writes=off",
                "-c", "shared_buffers=64MB", "-c", "max_connections=300", "-c", "jit=off")
            .Build();

        await ContainerStart.WithinLimitAsync("The shared test Postgres container", container.StartAsync);
        return new Server(
            new NpgsqlConnectionStringBuilder
            {
                Host = container.Hostname,
                Port = container.GetMappedPublicPort(5432),
                Username = "postgres",
                Password = SuperPassword,
            },
            namePrefix: string.Empty)
        {
            Container = container,
        };
    }

    internal static string RepositoryFile(string relativePath) => Path.Join(RepoTree.Root, relativePath);

    /// <summary>
    /// Sets a shared server up for this process. Test processes from any worktree use one server at
    /// once, so each keeps to databases of its own: every name starts <c>ntr_{run}_</c>, where
    /// <c>run</c> is a random tag the process holds as a session advisory lock (its lease) for its
    /// life. The process drops its databases on exit. One killed first leaves them behind, and since
    /// its lease went with its connection, the next process to start drops them.
    /// </summary>
    /// <remarks>
    /// Roles are cluster-wide, so every process shares them: each start creates any that are missing
    /// and sets this class's passwords, under an advisory lock so that processes starting together do
    /// not race. The role and per-database statements are read from the container bootstrap script,
    /// so the two paths run the same bootstrap. Point the variable only at a server kept for tests,
    /// since it resets those roles' passwords.
    /// </remarks>
    private static class ExternalServer
    {
        private const string RunPrefix = "ntr_";
        private const int RunTagLength = 8;

        /// <summary>The bytes the run's name prefix, <c>ntr_{run}_</c>, adds to every database name.</summary>
        public const int RunPrefixLength = 4 + RunTagLength + 1;
        private const string BootstrapScript = "docs/postgres/container-init/00-init.sh";

        // Advisory locks are scoped to a database, so every one here is taken in "postgres".
        private const int LeaseLockClass = 0x4E4F4354;
        private const int BootstrapLockClass = 0x4E4F4355;

        private static readonly Regex CreateRole = new(@"^CREATE ROLE (\w+)\s+(.+)$", RegexOptions.Singleline);
        private static readonly Regex PsqlVariable = new(@":'(\w+)'|:""(\w+)""");

        private static NpgsqlConnection? _lease;

        public static async Task<Server> StartAsync(string connectionString)
        {
            var superuser = new NpgsqlConnectionStringBuilder(connectionString);
            var run = RandomNumberGenerator.GetHexString(RunTagLength, lowercase: true);
            var prefix = $"{RunPrefix}{run}_";
            var maintenance = new NpgsqlConnectionStringBuilder(connectionString)
            {
                Database = "postgres",
                Pooling = false,
                IncludeErrorDetail = true,
                KeepAlive = 30,
            }.ConnectionString;

            _lease = new NpgsqlConnection(maintenance);
            await _lease.OpenAsync();
            await _lease.ExecuteAsync($"SELECT pg_advisory_lock({LeaseLockClass}, {LockKey(run)})");
            AppDomain.CurrentDomain.ProcessExit += (_, _) => DropRun(prefix, maintenance);

            await DropDeadRunsAsync(_lease, run);

            var (roles, perDatabase) = ReadBootstrap();
            await using (var bootstrap = new NpgsqlConnection(maintenance))
            {
                await bootstrap.OpenAsync();
                await bootstrap.ExecuteAsync($"SELECT pg_advisory_lock({BootstrapLockClass}, 0)");
                foreach (var (role, options) in roles)
                {
                    await bootstrap.ExecuteAsync(
                        $"DO $$ BEGIN IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '{role}') THEN CREATE ROLE {role}; END IF; END $$");
                    await bootstrap.ExecuteAsync(Substitute($"ALTER ROLE {role} {options}", database: null));
                }
            }

            var server = new Server(superuser, prefix)
            {
                EnsureLeaseAsync = () => EnsureLeaseHeldAsync(run),
            };
            await using (var maintenanceConnection = new NpgsqlConnection(maintenance))
            {
                await maintenanceConnection.OpenAsync();
                await maintenanceConnection.ExecuteAsync($"""CREATE DATABASE "{server.EmptyTemplateName}" TEMPLATE template0""");
            }

            await using var empty = new NpgsqlConnection(server.SuperuserConnectionString(server.EmptyTemplateName) + ";Pooling=false");
            await empty.OpenAsync();
            foreach (var statement in perDatabase)
            {
                await empty.ExecuteAsync(Substitute(statement, server.EmptyTemplateName));
            }

            return server;
        }

        private static uint RunKey(string run) => uint.Parse(run, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

        private static int LockKey(string run) => unchecked((int)RunKey(run));

        /// <summary>
        /// Fails unless this process still holds its lease. A lease lost with its connection (the server
        /// restarted, or the machine slept) lets the next process to start drop this run's databases as
        /// a dead run's, and a test would then fail on a missing database with nothing to say why.
        /// </summary>
        private static async Task EnsureLeaseHeldAsync(string run)
        {
            try
            {
                if (_lease is { State: ConnectionState.Open } && await _lease.ScalarAsync<bool>(
                        $"""
                        SELECT EXISTS (SELECT FROM pg_locks
                                       WHERE locktype = 'advisory' AND classid = {LeaseLockClass} AND objid = {RunKey(run)}
                                         AND objsubid = 2 AND pid = pg_backend_pid() AND granted)
                        """))
                {
                    return;
                }
            }
            catch (NpgsqlException e)
            {
                throw LeaseLost(run, e);
            }

            throw LeaseLost(run, null);
        }

        private static InvalidOperationException LeaseLost(string run, Exception? cause) => new(
            $"This test process lost its lease (run {run}) on the {ServerVariable} server, so another process may "
            + "have dropped its databases as a dead run's. Was the server restarted, or the machine asleep? Run the tests again.",
            cause);

        /// <summary>Drops the databases of every run whose lease no session holds.</summary>
        private static async Task DropDeadRunsAsync(NpgsqlConnection lease, string run)
        {
            var databases = await lease.QueryAsync(
                $"SELECT datname FROM pg_database WHERE datname ~ '^{RunPrefix}[0-9a-f]{{{RunTagLength}}}_'", r => r.GetString(0));

            foreach (var dead in databases.GroupBy(d => d.Substring(RunPrefix.Length, RunTagLength)).Where(g => g.Key != run))
            {
                var key = LockKey(dead.Key);
                if (!await lease.ScalarAsync<bool>($"SELECT pg_try_advisory_lock({LeaseLockClass}, {key})"))
                {
                    continue;
                }

                try
                {
                    foreach (var database in dead)
                    {
                        await lease.ExecuteAsync($"""DROP DATABASE IF EXISTS "{database}" WITH (FORCE)""");
                    }
                }
                finally
                {
                    await lease.ExecuteAsync($"SELECT pg_advisory_unlock({LeaseLockClass}, {key})");
                }
            }
        }

        /// <remarks>
        /// Synchronous, since a process-exit handler does not wait for a task, and in parallel, since
        /// VSTest kills a test host that has not exited soon after the run
        /// (<c>VSTEST_TESTHOST_SHUTDOWN_TIMEOUT</c>, which <c>scripts/test-gate.sh</c> raises).
        /// </remarks>
        private static void DropRun(string prefix, string maintenance)
        {
            using var lease = _lease;
            NpgsqlConnection.ClearAllPools();
            try
            {
                // Its own connection, not the lease's, which may be the one that was lost.
                var databases = new List<string>();
                using var listing = new NpgsqlConnection(maintenance);
                listing.Open();
                using (var list = new NpgsqlCommand("SELECT datname FROM pg_database WHERE starts_with(datname, @prefix)", listing))
                {
                    list.Parameters.AddWithValue("prefix", prefix);
                    using var reader = list.ExecuteReader();
                    while (reader.Read())
                    {
                        databases.Add(reader.GetString(0));
                    }
                }

                Parallel.ForEach(databases, new ParallelOptions { MaxDegreeOfParallelism = 8 }, database =>
                {
                    try
                    {
                        using var conn = new NpgsqlConnection(maintenance);
                        conn.Open();
                        using var drop = new NpgsqlCommand($"""DROP DATABASE IF EXISTS "{database}" WITH (FORCE)""", conn);
                        drop.ExecuteNonQuery();
                    }
                    catch (NpgsqlException)
                    {
                        // Left for the next process to start, which drops it once this lease has gone.
                    }
                });
            }
            catch (NpgsqlException)
            {
                // As above, for every database of the run.
            }
        }

        /// <returns>
        /// The <c>CREATE ROLE</c> statements of the bootstrap script as role and options, and the rest,
        /// which set up the database the script runs in.
        /// </returns>
        private static (List<(string Role, string Options)> Roles, List<string> PerDatabase) ReadBootstrap()
        {
            var script = File.ReadAllText(RepositoryFile(BootstrapScript)).ReplaceLineEndings("\n");
            const string open = "<<'SQL'\n";
            var start = script.IndexOf(open, StringComparison.Ordinal);
            var end = start < 0 ? -1 : script.IndexOf("\nSQL", start, StringComparison.Ordinal);
            if (end < 0)
            {
                throw new InvalidOperationException($"{BootstrapScript} no longer holds its SQL in a <<'SQL' heredoc.");
            }

            var sql = string.Join('\n', script[(start + open.Length)..end]
                .Split('\n')
                .Where(line => !line.TrimStart().StartsWith("--", StringComparison.Ordinal)
                    // psql's own command; Substitute supplies the variable it sets.
                    && !line.StartsWith(@"\getenv ", StringComparison.Ordinal)));

            var roles = new List<(string, string)>();
            var perDatabase = new List<string>();
            foreach (var statement in sql.Split(';').Select(s => s.Trim()).Where(s => s.Length > 0))
            {
                var role = CreateRole.Match(statement);
                if (role.Success)
                {
                    roles.Add((role.Groups[1].Value, role.Groups[2].Value));
                }
                else
                {
                    perDatabase.Add(statement);
                }
            }

            return (roles, perDatabase);
        }

        private static string Substitute(string statement, string? database) =>
            PsqlVariable.Replace(statement, m => (m.Groups[1].Success, m.Groups[1].Value, m.Groups[2].Value) switch
            {
                (true, "migrator_password", _) => $"'{MigratorPassword}'",
                (true, "app_password", _) => $"'{AppPassword}'",
                (true, "web_password", _) => $"'{WebPassword}'",
                (false, _, "DBNAME") when database is not null => $"\"{database}\"",
                _ => throw new InvalidOperationException(
                    $"{BootstrapScript} uses the psql variable {m.Value}, which {nameof(SharedPostgres)} does not supply here."),
            });
    }

    /// <param name="superuser">Host, port and superuser credentials; its database is ignored.</param>
    /// <param name="namePrefix">Prepended to every database the process creates, templates included.</param>
    private sealed class Server(NpgsqlConnectionStringBuilder superuser, string namePrefix)
    {
        private readonly ConcurrentDictionary<int, Lazy<Task<string>>> _checkpoints = new();
        private int _sequence;

        public Task MigratedTemplateReady { get; set; } = Task.CompletedTask;

        /// <summary>The container the server runs in, if the process started one; held so it stays reachable.</summary>
        public PostgreSqlContainer? Container { get; init; }

        /// <summary>Run before each database is created; fails if creating one is no longer safe.</summary>
        public Func<Task> EnsureLeaseAsync { get; init; } = () => Task.CompletedTask;

        public string EmptyTemplateName { get; } = Named(namePrefix, EmptyTemplate);

        public string MigratedTemplateName { get; } = Named(namePrefix, MigratedTemplate);

        /// <summary>
        /// <paramref name="name"/> with the run's prefix. It is held to the limit less the shared
        /// server's prefix even where the prefix is empty, so a name too long for a shared server fails
        /// in CI too, rather than only on a machine that shares one.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="name"/> is too long.</exception>
        private static string Named(string namePrefix, string name)
        {
            var limit = MaxIdentifierBytes - ExternalServer.RunPrefixLength;
            if (Encoding.UTF8.GetByteCount(name) > limit)
            {
                throw new ArgumentException(
                    $"The test database name '{name}' is longer than {limit} bytes, the most a database name may take "
                    + $"before a shared server's run prefix ({ExternalServer.RunPrefixLength} bytes) reaches PostgreSQL's "
                    + $"{MaxIdentifierBytes}. Shorten the fixture's prefix.",
                    nameof(name));
            }

            return namePrefix + name;
        }

        public string SuperuserConnectionString(string database) =>
            ConnectionString(database, superuser.Username!, superuser.Password!);

        private string ConnectionString(string database, string user, string password) =>
            new NpgsqlConnectionStringBuilder(superuser.ConnectionString)
            {
                Database = database,
                Username = user,
                Password = password,
                IncludeErrorDetail = true,
                // Only a MigratedDatabase is dropped when its fixture is done. The idle connections to any other hold
                // server slots until pruned. Three pruning samples, so one idle between leases is kept.
                ConnectionIdleLifetime = 30,
            }.ConnectionString;

        public async Task BuildMigratedTemplateAsync()
        {
            await CloneIntoAsync(EmptyTemplateName, MigratedTemplateName);
            var migrator = ConnectionString(MigratedTemplateName, "nocturne_migrator", MigratorPassword);

            // What the API runs at startup, in the same order.
            await DatabaseInitializationExtensions.RunMigrationsAsync(migrator, NullLogger.Instance, new TenantConnectionInterceptor());
            await DatabaseInitializationExtensions.ReconcileShareRlsPoliciesAsync(migrator, NullLogger.Instance);
            await DatabaseInitializationExtensions.ReconcileTenantTableStorageParametersAsync(migrator, NullLogger.Instance);

            // Pooled connections would keep the template "in use" and fail every clone.
            await using var pooled = new NpgsqlConnection(migrator);
            NpgsqlConnection.ClearPool(pooled);
        }

        /// <returns>The template database holding checkpoint <paramref name="k"/>; checkpoint 0 is the empty one.</returns>
        public Task<string> CheckpointAsync(int k) =>
            k == 0
                ? Task.FromResult(EmptyTemplateName)
                : _checkpoints.GetOrAdd(k, n => new(() => BuildCheckpointAsync(n), LazyThreadSafetyMode.ExecutionAndPublication)).Value;

        /// <remarks>
        /// Migrates without pooling, so no connection outlives the build to keep the template "in use",
        /// whatever data source EF builds over the connection string.
        /// </remarks>
        private async Task<string> BuildCheckpointAsync(int k)
        {
            var source = await CheckpointAsync(k - 1);
            var name = Named(namePrefix, $"nocturne_checkpoint_{k * CheckpointInterval}");
            await CloneIntoAsync(source, name);

            var migrator = ConnectionString(name, "nocturne_migrator", MigratorPassword) + ";Pooling=false";
            await MigrateAsync(migrator, Migrations.Value[k * CheckpointInterval - 1]);
            return name;
        }

        public async Task<TestDatabase> CloneAsync(string template, string prefix)
        {
            var name = Named(namePrefix, $"{prefix}_{Interlocked.Increment(ref _sequence)}");
            await CloneIntoAsync(template, name);
            return new TestDatabase(
                name,
                ConnectionString(name, "nocturne_migrator", MigratorPassword),
                ConnectionString(name, "nocturne_app", AppPassword),
                SuperuserConnectionString(name));
        }

        private async Task CloneIntoAsync(string template, string name)
        {
            await CloneLock.WaitAsync();
            try
            {
                await EnsureLeaseAsync();
                await using var conn = new NpgsqlConnection(SuperuserConnectionString("postgres") + ";Pooling=false");
                await conn.OpenAsync();
                // FILE_COPY rather than the default WAL_LOG, which writes every page of the template
                // through the WAL; with fsync off the copy and its checkpoint cost next to nothing.
                // Database-level grants and settings live on the database object, which a template copy
                // does not carry; everything inside it (schema owner, default privileges) it does.
                await using var cmd = new NpgsqlCommand(
                    $"""
                    CREATE DATABASE "{name}" TEMPLATE "{template}" OWNER nocturne_migrator STRATEGY = FILE_COPY;
                    GRANT CONNECT ON DATABASE "{name}" TO nocturne_app;
                    GRANT CONNECT ON DATABASE "{name}" TO nocturne_web;
                    ALTER DATABASE "{name}" SET random_page_cost = {RandomPageCost};
                    """,
                    conn);
                await cmd.ExecuteNonQueryAsync();
            }
            finally
            {
                CloneLock.Release();
            }
        }
    }
}

/// <summary>A database on <see cref="SharedPostgres"/>, reachable as each of the production roles.</summary>
/// <param name="Name">The database name.</param>
/// <param name="MigratorConnectionString">As <c>nocturne_migrator</c>: owns the schema, still bound by FORCE RLS.</param>
/// <param name="AppConnectionString">As <c>nocturne_app</c>: the runtime role.</param>
/// <param name="SuperuserConnectionString">As the bootstrap superuser, for setup a test cannot do through the roles.</param>
public sealed record TestDatabase(
    string Name,
    string MigratorConnectionString,
    string AppConnectionString,
    string SuperuserConnectionString);
