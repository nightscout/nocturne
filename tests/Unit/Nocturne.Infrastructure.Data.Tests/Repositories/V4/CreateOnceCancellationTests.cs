using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// A dropped connection cancels the request. A create under a chosen id still links and announces what it
/// committed, and so does a repeat that corrects it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public sealed class CreateOnceCancellationTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-00000000000a");

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Tenant, "tenant-a");
    private readonly NocturneDbContext _context;

    public CreateOnceCancellationTests() => _context = _db.CreateContext();

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task What_follows_the_commit_is_not_cancelled_with_the_request()
    {
        var linker = new Mock<IDuplicateLinker>();
        var changes = new Mock<IRecordChangePublisher>();
        var repository = new BolusRepository(
            new TestNocturneDbContextFactory(_context), linker.Object, new TestAuditActor(),
            NullLogger<BolusRepository>.Instance, changes.Object);
        using var request = new CancellationTokenSource();
        var id = Guid.NewGuid();
        Bolus Dose(double insulin) => new() { Id = id, Timestamp = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc), Insulin = insulin };

        await repository.CreateOnceAsync(Dose(5), repeat: false, WriteOrigin.Live, request.Token);
        await repository.CreateOnceAsync(Dose(3), repeat: true, WriteOrigin.Live, request.Token);

        var tokens = linker.Invocations.Concat(changes.Invocations)
            .SelectMany(call => call.Arguments.OfType<CancellationToken>()).ToList();
        tokens.Should().HaveCountGreaterThan(3).And.OnlyContain(token => !token.CanBeCanceled);
    }
}
