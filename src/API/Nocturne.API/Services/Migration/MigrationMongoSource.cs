using System.Net;
using System.Net.Sockets;
using DnsClient;
using MongoDB.Driver;
using MongoDB.Driver.Core.Configuration;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.API.Services.Migration;

/// <summary>
/// The connection to a MongoDB an import reads, closed when disposed.
/// </summary>
/// <remarks>
/// Only the ways to sign in that the connection string carries whole are accepted. The others make
/// the driver sign in as the machine it runs on: a cloud identity, or a Kerberos ticket.
/// <para>
/// The driver shares one set of connections between equal settings and keeps it for the life of the
/// process, whatever is done with the client. Each source takes a set of its own, so that it can be
/// closed under nobody else.
/// </para>
/// <para>
/// A connection string stands for more hosts than it names: the records of a mongodb+srv address and
/// the members a replica set announces, and the driver looks up the address of each when it connects. So the
/// address reached is judged by the policy of the source before anything is sent to it. Through a
/// proxy that is the address of the proxy, which looks up the others itself.
/// </para>
/// <para>
/// The records of a mongodb+srv address are looked up once for a source, which is opened from the servers they
/// named then. The driver would ask again, and could be given others than those that were judged.
/// </para>
/// <para>
/// The members a replica set announces may be at private addresses only where each server the connection
/// string stands for may be (<see cref="IPrivateAddressRule"/>). A set of the server's own network can then
/// name its members as it likes, and a public server cannot name one there.
/// </para>
/// </remarks>
internal sealed class MigrationMongoSource : IDisposable
{
    private static readonly HashSet<string> s_mechanisms = new(StringComparer.OrdinalIgnoreCase)
    {
        "SCRAM-SHA-1",
        "SCRAM-SHA-256",
        "PLAIN",
        "MONGODB-X509",
    };

    private readonly MongoClient _client;

    private MigrationMongoSource(MongoClient client, IMongoDatabase database)
    {
        _client = client;
        Database = database;
    }

    public IMongoDatabase Database { get; }

    /// <summary>Set when an address was refused that <see cref="OutboundAddressPolicy.NotLinkLocal"/> lets through.</summary>
    private volatile bool _refusedPrivateAddress;

    /// <exception cref="MigrationSourceException">The database is at a private address the policy refuses.</exception>
    public async Task<List<string>> ListCollectionNamesAsync(CancellationToken ct)
    {
        try
        {
            using var names = await Database.ListCollectionNamesAsync(cancellationToken: ct);
            return await names.ToListAsync(ct);
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException && _refusedPrivateAddress)
        {
            throw new MigrationSourceException(
                "The MongoDB is at a private address this import may not reach",
                MigrationFailureCause.PrivateAddressNotAllowed,
                ex);
        }
    }

    /// <summary>Why this connection string or database name cannot be used, or null. Asks no server, DNS included.</summary>
    public static MigrationConnectionFailure? Refusal(string connectionString, string databaseName) =>
        !DatabaseNamespace.IsValid(databaseName)
            ? MigrationConnectionFailure.MongoDatabaseNameInvalid
            : ReadServers(connectionString, url => url).Refusal;

    /// <summary>
    /// The servers <paramref name="connectionString"/> stands for, each a scheme, host and port; none for one that
    /// is refused or cannot be looked up.
    /// </summary>
    public static IReadOnlyList<string> OriginsOf(string? connectionString)
    {
        if (string.IsNullOrEmpty(connectionString))
            return [];

        try
        {
            var (read, _) = ReadServers(connectionString, LookUp);
            return read?.Servers.Select(server => server.GetLeftPart(UriPartial.Authority)).ToList() ?? [];
        }
        catch (MigrationSourceException)
        {
            return [];
        }
    }

    /// <summary><see cref="Open(string, string, OutboundAddressPolicy, Func{IPAddress, bool})"/>, held to the addresses <paramref name="rule"/> permits.</summary>
    /// <exception cref="MigrationSourceException">As for <see cref="Open(string, string, OutboundAddressPolicy, Func{IPAddress, bool})"/>.</exception>
    public static async Task<MigrationMongoSource> OpenAsync(
        string connectionString, string databaseName, IPrivateAddressRule rule, CancellationToken ct,
        Func<MongoUrl, MongoUrl>? lookUp = null)
    {
        var read = Accepted(connectionString, databaseName, lookUp ?? LookUp);
        var policy = OutboundAddressPolicy.NotLinkLocal;
        foreach (var server in read.Servers)
        {
            if (!await rule.PermitsAsync(server, ct))
                policy = OutboundAddressPolicy.PubliclyRoutable;
        }

        return Open(read, databaseName, policy, mayReach: null);
    }

    /// <exception cref="MigrationSourceException">
    /// <see cref="Refusal"/> gives a reason, or the records a mongodb+srv address stands for cannot be looked up.
    /// </exception>
    public static MigrationMongoSource Open(
        string connectionString, string databaseName, OutboundAddressPolicy policy, Func<IPAddress, bool>? mayReach = null) =>
        Open(Accepted(connectionString, databaseName, LookUp), databaseName, policy, mayReach);

    /// <summary>A connection string and the servers it is sent to: the proxy where it names one.</summary>
    private sealed record ReadString(MongoUrl Url, IReadOnlyList<Uri> Servers);

    private static MongoUrl LookUp(MongoUrl url) =>
        url.Scheme is ConnectionStringScheme.MongoDBPlusSrv ? url.Resolve(resolveHosts: true) : url;

    private static ReadString Accepted(string connectionString, string databaseName, Func<MongoUrl, MongoUrl> lookUp)
    {
        ReadString? read = null;
        var refusal = Refusal(connectionString, databaseName);
        if (refusal is null)
            (read, refusal) = ReadServers(connectionString, lookUp);
        return read ?? throw Refused(refusal);
    }

    // The driver takes a host that no address can be made of. Building the address here refuses the string.
    private static (ReadString? Parsed, MigrationConnectionFailure? Refusal) ReadServers(
        string connectionString, Func<MongoUrl, MongoUrl> lookUp) =>
        Read(
            () =>
            {
                var url = lookUp(new MongoUrl(connectionString));
                var servers = url.ProxyHost is { Length: > 0 } proxy
                    ? [(proxy, url.ProxyPort ?? 1080)]
                    : url.Servers.Select(server => (server.Host, server.Port));
                return new ReadString(
                    url, servers.Select(server => new UriBuilder("mongodb", server.Item1, server.Item2).Uri).ToList());
            },
            read => read.Url.AuthenticationMechanism);

    private static MigrationSourceException Refused(MigrationConnectionFailure? refusal) =>
        new($"MongoDB source refused: {refusal}", MigrationFailureCause.NotSent);

    private static MigrationMongoSource Open(
        ReadString read, string databaseName, OutboundAddressPolicy policy, Func<IPAddress, bool>? mayReach)
    {
        var (settings, refusal) = Read(() => MongoClientSettings.FromUrl(read.Url), s => s.Credential?.Mechanism);
        if (settings is null)
            throw Refused(refusal);

        var own = new object();
        mayReach ??= address => OutboundDestination.IsAllowed(address, policy);
        MigrationMongoSource? source = null;
        settings.ClusterConfigurator = cluster =>
        {
            GC.KeepAlive(own);
            // The driver runs this on the connected socket, before it sends or reads on it.
            cluster.ConfigureTcp(tcp => tcp.With(socketConfigurator: (Action<Socket>)Judge));
        };

        var client = new MongoClient(settings);
        source = new MigrationMongoSource(client, client.GetDatabase(databaseName));
        return source;

        void Judge(Socket socket)
        {
            if (socket.RemoteEndPoint is IPEndPoint reached && mayReach(reached.Address))
                return;

            if (source is not null && socket.RemoteEndPoint is IPEndPoint refused
                && OutboundDestination.IsAllowed(refused.Address, OutboundAddressPolicy.NotLinkLocal))
                source._refusedPrivateAddress = true;
            throw new SocketException((int)SocketError.HostUnreachable);
        }
    }

    private static (T? Parsed, MigrationConnectionFailure? Refusal) Read<T>(Func<T> parse, Func<T, string?> signIn)
        where T : class
    {
        try
        {
            var parsed = parse();
            return signIn(parsed) is { Length: > 0 } mechanism && !s_mechanisms.Contains(mechanism)
                ? (null, MigrationConnectionFailure.MongoSignInUnsupported)
                : (parsed, null);
        }
        catch (DnsResponseException)
        {
            throw new MigrationSourceException("The MongoDB address could not be looked up", MigrationFailureCause.Unreachable);
        }
        // The driver's messages repeat the string, password included, so its exception goes no further.
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException
            or NotSupportedException or MongoException)
        {
            return (null, MigrationConnectionFailure.MongoConnectionStringInvalid);
        }
    }

    public void Dispose() => ClusterRegistry.Instance.UnregisterAndDisposeCluster(_client.Cluster);
}
