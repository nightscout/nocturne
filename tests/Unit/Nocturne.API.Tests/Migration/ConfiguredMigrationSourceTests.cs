using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// What a test and a start read when the instance's settings name a source: a blank field is the
/// configured value for a caller with standing over the instance, and a stored credential goes only
/// where the settings point it.
/// </summary>
[Trait("Category", "Unit")]
public class ConfiguredMigrationSourceTests
{
    private const string Url = "https://configured.invalid";
    private const string Secret = "stored-api-secret";
    private const string Mongo = "mongodb://owner:hunter2@db.invalid";
    private const string Database = "nightscout";

    private static Dictionary<string, string?> AllSettings() => new()
    {
        ["MIGRATION_MODE"] = "Api",
        ["MIGRATION_NS_URL"] = Url,
        ["MIGRATION_NS_API_SECRET"] = Secret,
        ["MIGRATION_MONGO_CONNECTION_STRING"] = Mongo,
        ["MIGRATION_MONGO_DATABASE_NAME"] = Database,
    };

    private sealed record Sent(string? Url, string? Secret, string? Mongo, string? Database);

    /// <summary>What reached the job service, or what the caller was refused with.</summary>
    private sealed record Outcome(Sent? Read, string? Refusal);

    private static async Task<(MigrationController Controller, Mock<IMigrationJobService> Jobs, ServiceProvider Provider)> BuildAsync(
        Dictionary<string, string?> settings, bool standing, HttpMessageHandler? handler = null, PrivateOrigins? privateOrigins = null)
    {
        var provider = MigrationJobHarness.BuildProvider(handler ?? new HeaderRecorder());
        var tenant = MigrationJobHarness.NewTenant();
        await using (var seedScope = provider.CreateAsyncScope())
        {
            var db = await seedScope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
            await using (db)
            {
                foreach (var id in standing ? [tenant.TenantId] : new[] { tenant.TenantId, Guid.CreateVersion7() })
                    db.Tenants.Add(new TenantEntity { Id = id, Slug = $"t{id:N}", DisplayName = "Tenant", IsActive = true });
                await db.SaveChangesAsync();
            }
        }

        var real = MigrationJobHarness.CreateService(
            provider, new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        var jobs = new Mock<IMigrationJobService>();
        jobs.Setup(j => j.ResolveSource(It.IsAny<MigrationSourceFields>(), It.IsAny<bool>()))
            .Returns((MigrationSourceFields requested, bool held) => real.ResolveSource(requested, held));
        jobs.Setup(j => j.GetPendingConfig(It.IsAny<bool>())).Returns((bool held) => real.GetPendingConfig(held));
        jobs.Setup(j => j.TestConnectionAsync(It.IsAny<TestMigrationConnectionRequest>(), It.IsAny<CancellationToken>()))
            .Returns((TestMigrationConnectionRequest request, CancellationToken ct) => real.TestConnectionAsync(request, ct));
        jobs.Setup(j => j.StartMigrationAsync(
                It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .Returns((StartMigrationRequest request, TenantContext? owner, CredentialMaker? starter, CancellationToken ct) =>
                real.StartMigrationAsync(request, owner, starter, ct));

        var services = provider.CreateScope().ServiceProvider;
        services.GetRequiredService<ITenantAccessor>().SetTenant(tenant);
        var http = new DefaultHttpContext { RequestServices = services };
        http.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            SubjectId = Guid.CreateVersion7(),
            TenantId = tenant.TenantId,
        };
        var controller = new MigrationController(
            jobs.Object, Mock.Of<IConnectorConfigurationService>(), new SettableTenantAccessor(tenant),
            privateOrigins ?? NoPrivateOrigins.Instance, TimeProvider.System, NullLogger<MigrationController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
        return (controller, jobs, provider);
    }

    /// <summary>
    /// Sends <paramref name="sent"/> as a start, or as a test. A test's MongoDB client is never
    /// opened: the job service is replaced for it.
    /// </summary>
    private static async Task<Outcome> SendAsync(
        bool start, MigrationMode mode, Sent sent, Dictionary<string, string?>? settings = null, bool standing = true)
    {
        var (controller, jobs, provider) = await BuildAsync(settings ?? AllSettings(), standing);
        await using var owned = provider;

        Sent? read = null;
        jobs.Setup(j => j.StartMigrationAsync(
                It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .Callback((StartMigrationRequest r, TenantContext? _, CredentialMaker? _, CancellationToken _) =>
                read = new Sent(r.NightscoutUrl, r.NightscoutApiSecret, r.MongoConnectionString, r.MongoDatabaseName))
            .ReturnsAsync(new MigrationJobInfo { Id = Guid.CreateVersion7(), Mode = mode, CreatedAt = DateTime.UtcNow });

        if (start)
        {
            var started = await controller.StartMigration(
                new StartMigrationRequest
                {
                    Mode = mode,
                    NightscoutUrl = sent.Url,
                    NightscoutApiSecret = sent.Secret,
                    MongoConnectionString = sent.Mongo,
                    MongoDatabaseName = sent.Database,
                },
                CancellationToken.None);
            return new Outcome(read, Code(started.Result));
        }

        string? failure = null;
        jobs.Setup(j => j.TestConnectionAsync(It.IsAny<TestMigrationConnectionRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (TestMigrationConnectionRequest r, CancellationToken ct) =>
            {
                if (r.Mode == MigrationMode.MongoDb && (r.MongoConnectionString is null || r.MongoDatabaseName is null))
                {
                    var refused = await MigrationJobHarness.CreateService(provider).TestConnectionAsync(r, ct);
                    failure = refused.Failure.ToString();
                    return refused;
                }

                read = new Sent(r.NightscoutUrl, r.NightscoutApiSecret, r.MongoConnectionString, r.MongoDatabaseName);
                return new TestMigrationConnectionResult { IsSuccess = true };
            });
        var tested = await controller.TestConnection(
            new TestMigrationConnectionRequest
            {
                Mode = mode,
                NightscoutUrl = sent.Url,
                NightscoutApiSecret = sent.Secret,
                MongoConnectionString = sent.Mongo,
                MongoDatabaseName = sent.Database,
            },
            CancellationToken.None);
        return new Outcome(read, Code(tested.Result) ?? failure);
    }

    private static string? Code(IActionResult? result) =>
        result is ObjectResult { Value: ProblemDetails problem } ? problem.Extensions["code"]?.ToString() : null;

    private static void ShouldRead(Outcome outcome, Sent expected)
    {
        outcome.Refusal.Should().BeNull();
        outcome.Read.Should().Be(expected);
    }

    private static void ShouldBeRefused(Outcome outcome, bool start, string code, MigrationConnectionFailure failure)
    {
        outcome.Read.Should().BeNull();
        outcome.Refusal.Should().Be(start ? code : failure.ToString());
    }

    [Theory]
    [CombinatorialValues(null, "", "  ")]
    public async Task A_blank_address_and_secret_read_the_configured_ones(bool start, string? blank) =>
        ShouldRead(
            await SendAsync(start, MigrationMode.Api, new Sent(blank, blank, null, null)),
            new Sent(Url, Secret, null, null));

    [Theory]
    [CombinatorialValues(Url, "https://other.invalid")]
    public async Task A_typed_address_never_gets_the_stored_secret(bool start, string? typed)
    {
        ShouldRead(
            await SendAsync(start, MigrationMode.Api, new Sent(typed, "", null, null)),
            new Sent(typed, null, null, null));
        ShouldRead(
            await SendAsync(start, MigrationMode.Api, new Sent(typed, "typed", null, null)),
            new Sent(typed, "typed", null, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_typed_secret_wins_at_the_configured_address(bool start) =>
        ShouldRead(
            await SendAsync(start, MigrationMode.Api, new Sent("", "typed", null, null)),
            new Sent(Url, "typed", null, null));

    [Theory]
    [CombinatorialValues(null, " ", Database)]
    public async Task A_blank_connection_string_reads_the_configured_one_and_database(bool start, string? database) =>
        ShouldRead(
            await SendAsync(start, MigrationMode.MongoDb, new Sent(null, null, " ", database)),
            new Sent(null, null, Mongo, Database));

    [Theory]
    [CombinatorialValues("other", "Nightscout")]
    public async Task The_stored_connection_string_opens_no_other_database(bool start, string? database) =>
        ShouldBeRefused(
            await SendAsync(start, MigrationMode.MongoDb, new Sent(null, null, "", database)),
            start, MigrationProblemCodes.MongoConnectionMissing, MigrationConnectionFailure.MongoConnectionStringMissing);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_no_configured_database_the_request_names_the_one_to_open(bool start)
    {
        var settings = AllSettings();
        settings["MIGRATION_MONGO_DATABASE_NAME"] = " ";

        ShouldRead(
            await SendAsync(start, MigrationMode.MongoDb, new Sent(null, null, "", "typed-db"), settings),
            new Sent(null, null, Mongo, "typed-db"));
        ShouldBeRefused(
            await SendAsync(start, MigrationMode.MongoDb, new Sent(null, null, "", ""), settings),
            start, MigrationProblemCodes.MongoDatabaseMissing, MigrationConnectionFailure.MongoDatabaseNameMissing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_typed_connection_string_wins_and_takes_no_database_from_the_settings(bool start)
    {
        const string typed = "mongodb://typed.invalid";

        ShouldRead(
            await SendAsync(start, MigrationMode.MongoDb, new Sent(null, null, typed, "other")),
            new Sent(null, null, typed, "other"));
        ShouldBeRefused(
            await SendAsync(start, MigrationMode.MongoDb, new Sent(null, null, typed, "")),
            start, MigrationProblemCodes.MongoDatabaseMissing, MigrationConnectionFailure.MongoDatabaseNameMissing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_without_standing_gets_nothing_of_the_settings(bool start)
    {
        (await SendAsync(start, MigrationMode.Api, new Sent("", "", null, null), standing: false))
            .Should().Be(new Outcome(null, MigrationProblemCodes.UrlMissing));
        ShouldRead(
            await SendAsync(start, MigrationMode.Api, new Sent(Url, " ", null, null), standing: false),
            new Sent(Url, null, null, null));
        ShouldBeRefused(
            await SendAsync(start, MigrationMode.MongoDb, new Sent(null, null, "", Database), standing: false),
            start, MigrationProblemCodes.MongoConnectionMissing, MigrationConnectionFailure.MongoConnectionStringMissing);
    }

    [Theory]
    [InlineData(MigrationMode.Api)]
    [InlineData(MigrationMode.MongoDb)]
    public async Task A_caller_held_to_the_last_24_hours_is_told_of_no_settings_and_tests_none(MigrationMode mode)
    {
        var (controller, jobs, provider) = await BuildAsync(AllSettings(), standing: true);
        await using var owned = provider;
        controller.HttpContext.SetGrantCeiling(new GrantCeiling(new HashSet<string> { Scope.FullAccess }, null, HistoryClamped: true));

        var pending = (await controller.GetPendingConfig()).Result.Should().BeOfType<OkObjectResult>().Subject.Value;
        var tested = await controller.TestConnection(new TestMigrationConnectionRequest { Mode = mode }, CancellationToken.None);

        pending.Should().BeOfType<PendingMigrationConfig>().Which.HasPendingConfig.Should().BeFalse();
        if (mode == MigrationMode.Api)
            Code(tested.Result).Should().Be(MigrationProblemCodes.UrlMissing);
        else
            tested.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<TestMigrationConnectionResult>()
                .Which.Failure.Should().Be(MigrationConnectionFailure.MongoConnectionStringMissing);
        jobs.Verify(
            j => j.TestConnectionAsync(It.Is<TestMigrationConnectionRequest>(r => r.MongoConnectionString != null || r.NightscoutUrl != null), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>With several sites, a private address needs a platform administrator, also one of the settings.</summary>
    [Theory]
    [InlineData(true, MigrationMode.Api)]
    [InlineData(false, MigrationMode.Api)]
    [InlineData(true, MigrationMode.MongoDb)]
    [InlineData(false, MigrationMode.MongoDb)]
    public async Task A_platform_administrator_lets_the_configured_source_be_at_a_private_address(bool start, MigrationMode mode)
    {
        var (controller, jobs, provider) = await BuildAsync(
            AllSettings(), standing: false,
            privateOrigins: new PrivateOrigins((_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("10.0.0.5")])));
        await using var owned = provider;
        controller.HttpContext.GetAuthContext()!.IsPlatformAdmin = true;
        IReadOnlyCollection<string> permitted = [];
        jobs.Setup(j => j.TestConnectionAsync(It.IsAny<TestMigrationConnectionRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => permitted = PrivateAddressPermit.Origins)
            .ReturnsAsync(new TestMigrationConnectionResult { IsSuccess = true });
        jobs.Setup(j => j.StartMigrationAsync(
                It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .Callback(() => permitted = PrivateAddressPermit.Origins)
            .ReturnsAsync(new MigrationJobInfo { Id = Guid.CreateVersion7(), Mode = mode, CreatedAt = DateTime.UtcNow });

        if (start)
            await controller.StartMigration(new StartMigrationRequest { Mode = mode }, CancellationToken.None);
        else
            await controller.TestConnection(new TestMigrationConnectionRequest { Mode = mode }, CancellationToken.None);

        permitted.Should().Equal(mode == MigrationMode.Api ? Url : "mongodb://db.invalid:27017");
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, " ")]
    [InlineData(false, null)]
    [InlineData(false, " ")]
    public async Task Without_a_mode_none_of_the_settings_is_used(bool start, string? mode)
    {
        var settings = AllSettings();
        settings["MIGRATION_MODE"] = mode;

        (await SendAsync(start, MigrationMode.Api, new Sent("", "", null, null), settings))
            .Refusal.Should().Be(MigrationProblemCodes.UrlMissing);
        (await SendAsync(start, MigrationMode.MongoDb, new Sent(null, null, "", ""), settings))
            .Read.Should().BeNull();
    }

    /// <summary>Every set of present settings, with only spaces standing for an absent one.</summary>
    [Fact]
    public async Task The_pending_config_reports_a_credential_exactly_when_a_blank_request_uses_it()
    {
        string[] names = ["MIGRATION_NS_URL", "MIGRATION_NS_API_SECRET", "MIGRATION_MONGO_CONNECTION_STRING", "MIGRATION_MONGO_DATABASE_NAME"];
        for (var present = 0; present < 1 << names.Length; present++)
        {
            var settings = AllSettings();
            for (var i = 0; i < names.Length; i++)
            {
                if ((present & (1 << i)) == 0)
                    settings[names[i]] = " ";
            }

            var (controller, _, provider) = await BuildAsync(settings, standing: true);
            await using var owned = provider;
            var pending = (PendingMigrationConfig)((OkObjectResult)(await controller.GetPendingConfig()).Result!).Value!;

            foreach (var start in new[] { true, false })
            {
                var api = await SendAsync(start, MigrationMode.Api, new Sent("", "", null, null), settings);
                var mongo = await SendAsync(start, MigrationMode.MongoDb, new Sent(null, null, "", pending.MongoDatabaseName ?? "typed-db"), settings);

                pending.HasApiSecret.Should().Be(api.Read?.Secret == Secret, "of settings {0}", present);
                pending.HasMongoConnectionString.Should().Be(mongo.Read?.Mongo == Mongo, "of settings {0}", present);
                (pending.NightscoutUrl is not null).Should().Be(api.Read is not null);
            }
        }
    }

    [Fact]
    public async Task A_blank_test_and_a_blank_start_send_the_stored_secret_and_no_answer_holds_it()
    {
        var handler = new HeaderRecorder();
        var (controller, _, provider) = await BuildAsync(AllSettings(), standing: true, handler);
        await using var owned = provider;
        var answers = new List<object?>();

        answers.Add((await controller.TestConnection(new TestMigrationConnectionRequest { Mode = MigrationMode.Api }, CancellationToken.None)).Result);
        handler.Secrets.Should().Equal(MigrationJob.HashApiSecret(Secret));
        handler.Hosts.Should().Equal("configured.invalid");

        answers.Add((await controller.StartMigration(new StartMigrationRequest { Mode = MigrationMode.Api }, CancellationToken.None)).Result);
        answers.Add((await controller.GetPendingConfig()).Result);

        foreach (var answer in answers)
        {
            JsonSerializer.Serialize(answer.Should().BeAssignableTo<ObjectResult>().Subject.Value)
                .Should().NotContain(Secret).And.NotContain("hunter2");
        }
    }

    [Fact]
    public async Task The_answer_to_a_blank_mongo_start_does_not_hold_the_stored_connection_string()
    {
        var (controller, _, provider) = await BuildAsync(AllSettings(), standing: true);
        await using var owned = provider;

        var started = await controller.StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.MongoDb }, CancellationToken.None);

        var answer = JsonSerializer.Serialize(started.Result.Should().BeOfType<AcceptedAtActionResult>().Subject.Value);
        answer.Should().Contain(Database).And.NotContain("hunter2").And.NotContain("db.invalid");
    }

    [Fact]
    public async Task A_stored_connection_string_the_driver_cannot_parse_reaches_no_answer_and_no_log()
    {
        // The driver hides the credentials of most strings it refuses, but not beside an unescaped slash.
        const string malformed = "mongodb://owner:hunter2/x@db.invalid/ns";
        var log = new WholeLog();
        await using var provider = MigrationJobHarness.BuildProvider(new HeaderRecorder());
        var service = new MigrationJobService(
            log, provider, new ConfigurationBuilder().Build(),
            provider.GetRequiredService<INocturneDbContextFactory>(), new MarkingSecrets(), TimeProvider.System);
        var tenant = MigrationJobHarness.NewTenant();

        var tested = await service.TestConnectionAsync(new TestMigrationConnectionRequest
        {
            Mode = MigrationMode.MongoDb,
            MongoConnectionString = malformed,
            MongoDatabaseName = Database,
        });
        await service.StartMigrationAsync(
            new StartMigrationRequest
            {
                Mode = MigrationMode.MongoDb,
                MongoConnectionString = malformed,
                MongoDatabaseName = Database,
            },
            tenant, starter: null);
        await MigrationJobHarness.RunToEndAsync(service, tenant);
        var ended = await service.GetHistoryAsync(tenant.TenantId);

        tested.Failure.Should().Be(MigrationConnectionFailure.MongoConnectionStringInvalid);
        ended.Should().ContainSingle().Which.State.Should().Be(MigrationJobState.Failed);
        log.Lines.Should().Contain(line => line.Contains("MongoDB source refused"));
        string.Join('\n', log.Lines).Should().NotContain("hunter2");
        JsonSerializer.Serialize(new object[] { tested, ended }).Should().NotContain("hunter2");
    }

    /// <summary>Each value with a start and with a test.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class CombinatorialValuesAttribute(params string?[] values) : Xunit.Sdk.DataAttribute
    {
        public override IEnumerable<object?[]> GetData(System.Reflection.MethodInfo testMethod) =>
            values.SelectMany(value => new[] { new object?[] { true, value }, [false, value] });
    }

    private sealed class HeaderRecorder : HttpMessageHandler
    {
        public List<string> Secrets { get; } = [];
        public List<string> Hosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Hosts.Add(request.RequestUri!.Host);
            if (request.Headers.TryGetValues("api-secret", out var secrets))
                Secrets.AddRange(secrets);
            return Task.FromResult(MigrationJobHarness.Json(System.Net.HttpStatusCode.OK, "{}"));
        }
    }

    /// <summary>Keeps every line as a sink writes it, the whole exception included.</summary>
    private sealed class WholeLog : ILogger<MigrationJobService>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add($"{formatter(state, exception)}\n{exception}");
    }
}
