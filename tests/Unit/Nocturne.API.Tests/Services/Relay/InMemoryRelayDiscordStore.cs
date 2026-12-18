using Nocturne.API.Services.Relay;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>An <see cref="IRelayDiscordStore"/> in memory, for the services that read and write it.</summary>
internal sealed class InMemoryRelayDiscordStore : IRelayDiscordStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, RelayLinkProof> _proofs = new(StringComparer.Ordinal);

    public RelayDiscordRecord Record { get; set; } = RelayDiscordRecord.None;

    /// <summary>The Discord users linked to a site here, as the chat identity directory holds them.</summary>
    public HashSet<string> Linked { get; } = new(StringComparer.Ordinal);

    public int HellosSaved { get; private set; }

    /// <summary>When set, the next save of a hello or a proof throws it, once.</summary>
    public Exception? FailNextSave { get; set; }

    public IReadOnlyCollection<RelayLinkProof> Proofs
    {
        get
        {
            lock (_lock)
                return [.. _proofs.Values];
        }
    }

    public Task<RelayDiscordRecord> ReadAsync(CancellationToken ct) => Task.FromResult(Record);

    public Task SaveHelloAsync(RelayDiscordHello? discord, CancellationToken ct)
    {
        ThrowIfFailing();
        Record = new RelayDiscordRecord(discord?.ApplicationId ?? Record.ApplicationId, discord?.ConnectCode);
        HellosSaved++;
        return Task.CompletedTask;
    }

    public Task SaveProofAsync(RelayLinkProof proof, CancellationToken ct)
    {
        ThrowIfFailing();
        lock (_lock)
            _proofs[proof.UserId] = proof;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RelayLinkProof>> ReadProofsAsync(DateTimeOffset now, CancellationToken ct)
    {
        lock (_lock)
        {
            foreach (var expired in _proofs.Values.Where(p => p.ExpiresAt <= now).ToList())
                _proofs.Remove(expired.UserId);
            return Task.FromResult<IReadOnlyList<RelayLinkProof>>([.. _proofs.Values]);
        }
    }

    public Task DeleteProofAsync(string userId, CancellationToken ct)
    {
        lock (_lock)
            _proofs.Remove(userId);
        return Task.CompletedTask;
    }

    private void ThrowIfFailing()
    {
        if (FailNextSave is { } failure)
        {
            FailNextSave = null;
            throw failure;
        }
    }

    public Task<IReadOnlySet<string>> LinkedUsersAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>>(Linked.ToHashSet(StringComparer.Ordinal));

    /// <summary>The Discord users each member linked to each site, for <see cref="LinkedUsersOfAsync"/>.</summary>
    public Dictionary<(Guid Tenant, Guid Subject), HashSet<string>> LinkedBy { get; } = [];

    public Task<IReadOnlySet<string>> LinkedUsersOfAsync(Guid tenantId, Guid subjectId, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>>(
            LinkedBy.TryGetValue((tenantId, subjectId), out var users) ? users.ToHashSet(StringComparer.Ordinal) : new HashSet<string>());
}
