using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Configuration;
using Nocturne.API.Services.Migration;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Migration;

[Trait("Category", "Unit")]
public class MigrationMongoSourceTests
{
    [Theory]
    [InlineData("mongodb://ns.example/db")]
    [InlineData("mongodb://user:pass@ns.example/db")]
    [InlineData("mongodb+srv://user:pass@cluster0.invalid/db?retryWrites=true&w=majority")]
    [InlineData("mongodb://user:pass@ns.example/db?authSource=admin&authMechanism=SCRAM-SHA-1")]
    [InlineData("mongodb://user:pass@ns.example/db?authMechanism=SCRAM-SHA-256")]
    [InlineData("mongodb://user:pass@ns.example/db?authMechanism=PLAIN&authSource=$external")]
    [InlineData("mongodb://ns.example/db?authMechanism=MONGODB-X509&tls=true")]
    public void AStringThatCarriesItsOwnSignIn_IsTaken(string connectionString) =>
        MigrationMongoSource.Refusal(connectionString, "db").Should().BeNull();

    [Theory]
    [InlineData("a.b")]
    [InlineData(" ")]
    public void ADatabaseNameMongoDbDoesNotAllow_IsRefusedBeforeAClientIsMade(string databaseName)
    {
        MigrationMongoSource.Refusal("mongodb://ns.example/db", databaseName)
            .Should().Be(MigrationConnectionFailure.MongoDatabaseNameInvalid);

        var open = () => MigrationMongoSource.Open("mongodb://ns.example/db", databaseName, OutboundAddressPolicy.NotLinkLocal);
        open.Should().Throw<MigrationSourceException>().Which.Cause.Should().Be(MigrationFailureCause.NotSent);
    }

    [Theory]
    [InlineData("mongodb://ns.example/?authMechanism=MONGODB-OIDC&authMechanismProperties=ENVIRONMENT:k8s")]
    [InlineData("mongodb://ns.example/?authMechanism=MONGODB-OIDC&authMechanismProperties=ENVIRONMENT:azure,TOKEN_RESOURCE:x")]
    [InlineData("mongodb://ns.example/?authMechanism=SCRAM-SHA-1&authMechanism=MONGODB-OIDC&authMechanismProperties=ENVIRONMENT:k8s")]
    [InlineData("mongodb://ns.example/?authMechanism=MONGODB-AWS")]
    [InlineData("mongodb+srv://cluster0.invalid/?authMechanism=MONGODB-AWS")]
    [InlineData("mongodb://user%40REALM@ns.example/?authMechanism=GSSAPI&authSource=$external")]
    public void AStringThatSignsInAsTheMachine_IsRefused(string connectionString)
    {
        MigrationMongoSource.Refusal(connectionString, "db").Should().NotBeNull();

        var open = () => MigrationMongoSource.Open(connectionString, "db", OutboundAddressPolicy.NotLinkLocal);
        open.Should().Throw<MigrationSourceException>().Which.Cause.Should().Be(MigrationFailureCause.NotSent);
    }

    [Theory]
    [InlineData("mongodb:/user:hunter2@ns.example/db")]
    [InlineData("mongodb://user:hunter2@ns.example:port/db")]
    [InlineData("mongodb://user:hunter2@ns.example/db?authMechanism=MONGODB-OIDC")]
    public async Task AStringThatIsRefused_IsNotLogged(string connectionString)
    {
        var logger = new ListLogger<MigrationJobService>();
        using var provider = new ServiceCollection().BuildServiceProvider();
        var service = MigrationJobHarness.CreateService(
            provider, new ConfigurationBuilder().Build(), logger: logger);

        var result = await service.TestConnectionAsync(new TestMigrationConnectionRequest
        {
            Mode = MigrationMode.MongoDb,
            MongoConnectionString = connectionString,
            MongoDatabaseName = "db",
        });

        result.IsSuccess.Should().BeFalse();
        result.Failure.Should().BeOneOf(
            MigrationConnectionFailure.MongoConnectionStringInvalid, MigrationConnectionFailure.MongoSignInUnsupported);
        logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task ADisposedSource_ConnectsNoMore_AndLeavesAnEqualOneOpen()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepted = 0;
        var accepting = Task.Run(async () =>
        {
            while (true)
            {
                using var connection = await listener.AcceptTcpClientAsync();
                Interlocked.Increment(ref accepted);
            }
        });
        var connectionString =
            $"mongodb://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/?heartbeatFrequencyMS=500&serverSelectionTimeoutMS=300";

        using var kept = MigrationMongoSource.Open(connectionString, "db", OutboundAddressPolicy.NotLinkLocal);
        var closed = MigrationMongoSource.Open(connectionString, "db", OutboundAddressPolicy.NotLinkLocal);
        closed.Database.Client.Cluster.Should().NotBeSameAs(kept.Database.Client.Cluster);
        closed.Dispose();

        var useClosed = async () => await closed.Database.ListCollectionNamesAsync();
        var useKept = async () => await kept.Database.ListCollectionNamesAsync();
        await useClosed.Should().ThrowAsync<ObjectDisposedException>();
        await useKept.Should().ThrowAsync<TimeoutException>("nothing there speaks MongoDB, and the client still asks");
        accepted.Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData("mongodb://localhost:{0}/?", true)]
    [InlineData("mongodb://localhost:{0}/?", false)]
    [InlineData("mongodb://members-the-proxy-knows.example/?proxyHost=localhost&proxyPort={0}&", true)]
    [InlineData("mongodb://members-the-proxy-knows.example/?proxyHost=localhost&proxyPort={0}&", false)]
    public async Task AHostIsSentToOnlyAtAnAddressTheServerMayCall(string connectionString, bool allowed)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = 0;
        var accepting = Task.Run(async () =>
        {
            while (true)
            {
                using var connection = await listener.AcceptTcpClientAsync();
                try
                {
                    Interlocked.Add(ref received, await connection.GetStream().ReadAsync(new byte[1024]));
                }
                catch (IOException)
                {
                    // The driver closed the connection.
                }
            }
        });
        var judged = new ConcurrentBag<IPAddress>();
        using var source = MigrationMongoSource.Open(
            string.Format(connectionString, ((IPEndPoint)listener.LocalEndpoint).Port) + "serverSelectionTimeoutMS=500",
            "db",
            OutboundAddressPolicy.NotLinkLocal,
            address =>
            {
                judged.Add(address);
                return allowed;
            });

        var use = async () => await source.Database.ListCollectionNamesAsync();
        await use.Should().ThrowAsync<TimeoutException>();

        judged.Should().NotBeEmpty().And.OnlyContain(address => IPAddress.IsLoopback(address));
        (received > 0).Should().Be(allowed);
    }

    [Theory]
    [InlineData("mongodb://ns.example/db", "mongodb://ns.example:27017")]
    [InlineData("mongodb://user:pass@one.example,two.example:27018/db", "mongodb://one.example:27017", "mongodb://two.example:27018")]
    [InlineData("mongodb://ns.example/db?proxyHost=proxy.example&proxyPort=1090", "mongodb://proxy.example:1090")]
    [InlineData("mongodb+srv://cluster0.invalid/db")]
    [InlineData("not a connection string")]
    [InlineData("mongodb://a b/db")]
    [InlineData("mongodb://ex..ample/db")]
    [InlineData(null)]
    public void TheServersOfAString_AreThoseItIsSentTo(string? connectionString, params string[] origins) =>
        MigrationMongoSource.OriginsOf(connectionString).Should().Equal(origins);

    [Theory]
    [InlineData("mongodb://a b/db")]
    [InlineData("mongodb://ex..ample/db")]
    [InlineData("mongodb://ns.example,foo|bar/db")]
    [InlineData("mongodb+srv://ex..ample.example/db")]
    [InlineData("mongodb://ns.example/db?proxyHost=a b")]
    public async Task AHostThatNoAddressCanBeMadeOf_IsRefused(string connectionString)
    {
        MigrationMongoSource.Refusal(connectionString, "db")
            .Should().Be(MigrationConnectionFailure.MongoConnectionStringInvalid);

        var open = () => MigrationMongoSource.OpenAsync(connectionString, "db", new EveryPrivateAddress(), CancellationToken.None);
        (await open.Should().ThrowAsync<MigrationSourceException>()).Which.Cause.Should().Be(MigrationFailureCause.NotSent);
    }

    [Fact]
    public async Task ASourceOfAnSrvAddress_IsOpenedFromTheServersThatWereJudged()
    {
        var lookups = 0;
        var judged = new List<Uri>();
        var rule = new Moq.Mock<IPrivateAddressRule>();
        rule.Setup(r => r.PermitsAsync(Moq.Capture.In(judged), Moq.It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(true));

        using var source = await MigrationMongoSource.OpenAsync(
            "mongodb+srv://cluster0.invalid/db", "db", rule.Object, CancellationToken.None,
            lookUp: _ => new MongoUrl($"mongodb://localhost:{++lookups}/db"));

        lookups.Should().Be(1);
        judged.Should().Equal(new Uri("mongodb://localhost:1"));
        var settings = source.Database.Client.Settings;
        settings.Scheme.Should().Be(ConnectionStringScheme.MongoDB, "the driver asks for the records of an srv address itself");
        settings.Servers.Should().Equal(new MongoServerAddress("localhost", 1));
    }

    private sealed class PermitOnlyRule : IPrivateAddressRule
    {
        public ValueTask<bool> PermitsAsync(Uri target, CancellationToken ct) =>
            ValueTask.FromResult(PrivateAddressPermit.Covers(target));
    }

    [Theory]
    [InlineData("localhost:{0}", true)]
    [InlineData("localhost:{0},192.0.2.1:27017", false)]
    [InlineData("127.0.0.1:{0}", false)]
    public async Task ASource_ReachesAPrivateAddress_OnlyWhereThePermitCoversEachServerOfTheString(string servers, bool reaches)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var permit = PrivateAddressPermit.Enter([$"mongodb://localhost:{port}"]);
        using var source = await MigrationMongoSource.OpenAsync(
            $"mongodb://{string.Format(servers, port)}/?serverSelectionTimeoutMS=500", "db", new PermitOnlyRule(), CancellationToken.None);

        var received = ReceivesAsync(listener);
        var failure = await AskAsync(source, until: () => received.IsCompleted);

        (failure is MigrationSourceException { Cause: MigrationFailureCause.PrivateAddressNotAllowed }).Should().Be(!reaches);
        received.IsCompletedSuccessfully.Should().Be(reaches);
    }

    /// <summary>Completes when a connection to <paramref name="listener"/> sends something.</summary>
    private static async Task ReceivesAsync(TcpListener listener)
    {
        while (true)
        {
            using var connection = await listener.AcceptTcpClientAsync();
            try
            {
                if (await connection.GetStream().ReadAsync(new byte[1024]) > 0)
                    return;
            }
            catch (IOException)
            {
                // The driver closed the connection.
            }
        }
    }

    /// <summary>
    /// The failure of a source where nothing speaks MongoDB. A busy machine can take longer than one selection
    /// timeout to connect at all, so it is asked until the address is refused or <paramref name="until"/> holds.
    /// </summary>
    private static async Task<Exception> AskAsync(MigrationMongoSource source, Func<bool> until)
    {
        for (var asked = 1; ; asked++)
        {
            var failure = (await FluentActions.Awaiting(() => source.ListCollectionNamesAsync(CancellationToken.None))
                .Should().ThrowAsync<Exception>()).Which;
            if (failure is MigrationSourceException || until() || asked == 60)
                return failure;
        }
    }

    [Fact]
    public async Task APrivateAddressThePolicyRefuses_IsNamedAsTheCause()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var source = MigrationMongoSource.Open(
            $"mongodb://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/?serverSelectionTimeoutMS=500",
            "db",
            OutboundAddressPolicy.PubliclyRoutable);

        (await AskAsync(source, until: () => false)).Should().BeOfType<MigrationSourceException>()
            .Which.Cause.Should().Be(MigrationFailureCause.PrivateAddressNotAllowed);
    }
}
