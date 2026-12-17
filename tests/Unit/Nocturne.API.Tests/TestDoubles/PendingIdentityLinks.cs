using System.Collections.Concurrent;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>Builds a <see cref="PendingIdentityLinkService"/> for tests of the services that hold one.</summary>
internal static class PendingIdentityLinks
{
    /// <summary>
    /// A service whose repositories find no account for any address, so it offers nothing, for a
    /// test that does not exercise offers.
    /// </summary>
    public static PendingIdentityLinkService OfferingNothing() =>
        Build(
            new Mock<IPendingIdentityLinkRepository>().Object,
            new Mock<ISubjectRepository>().Object,
            new Mock<ISubjectService>().Object,
            new Mock<IOidcProviderService>().Object);

    public static PendingIdentityLinkService Build(
        IPendingIdentityLinkRepository links,
        ISubjectRepository subjects,
        ISubjectService subjectService,
        IOidcProviderService providers,
        IAuthAuditService? audit = null,
        SignInMethodAddedNotifier? notifier = null,
        IDataProtectionProvider? dataProtection = null,
        TimeProvider? time = null) =>
        new(
            links,
            subjects,
            subjectService,
            providers,
            audit ?? new Mock<IAuthAuditService>().Object,
            notifier ?? new SignInMethodAddedNotifier(
                new Mock<IAccountLinkDelivery>().Object,
                Options.Create(new BaseDomainOptions()),
                NullLogger<SignInMethodAddedNotifier>.Instance),
            dataProtection ?? new EphemeralDataProtectionProvider(),
            time ?? TimeProvider.System,
            NullLogger<PendingIdentityLinkService>.Instance);
}

/// <summary>The store's contract, in memory: a deleted or expired link is never returned again.</summary>
internal sealed class InMemoryPendingIdentityLinks : IPendingIdentityLinkRepository
{
    public ConcurrentDictionary<Guid, PendingIdentityLink> Stored { get; } = new();

    public Task<Guid> CreateAsync(PendingIdentityLink link, CancellationToken ct)
    {
        var id = Guid.CreateVersion7();
        Stored[id] = link;
        return Task.FromResult(id);
    }

    public Task<PendingIdentityLink?> FindAsync(Guid id, DateTime now, CancellationToken ct) =>
        Task.FromResult(Stored.TryGetValue(id, out var link) && link.ExpiresAt > now ? link : null);

    public Task<bool> DeleteAsync(Guid id, CancellationToken ct) => Task.FromResult(Stored.TryRemove(id, out _));

    public Task<int> DeleteForSubjectAsync(Guid subjectId, CancellationToken ct) =>
        Task.FromResult(Stored.Where(l => l.Value.SubjectId == subjectId).Count(l => Stored.TryRemove(l.Key, out _)));

    public Task<int> DeleteExpiredAsync(DateTime cutoff, int batchSize, CancellationToken ct) => Task.FromResult(0);
}
