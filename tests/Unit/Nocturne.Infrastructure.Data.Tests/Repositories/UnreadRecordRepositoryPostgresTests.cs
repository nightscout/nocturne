using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="UnreadRecordRepository"/> on PostgreSQL under the runtime role and Row Level Security.
/// </summary>
[Trait("Category", "Integration")]
public class UnreadRecordRepositoryPostgresTests(UnreadRecordRepositoryPostgresTests.Database database)
    : IClassFixture<UnreadRecordRepositoryPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("unread_record_repo");

    private static readonly DateTimeOffset Start = new(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);

    private static UnreadRecord Dose(string key, int minute = 0) =>
        new(UnreadRecordKind.Insulin, key, Start.UtcDateTime.AddMinutes(minute));

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: TestContexts.RetryingBriefly);

    private UnreadRecordRepository Repository(Guid tenant) => new(new TestNocturneDbContextFactory(Context(tenant)), _clock);

    private async Task<Guid> SeedAsync(params string[] connectors)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"unread-{tenant:N}", "unread-record-test");
        }

        await using var db = Context(tenant);
        db.ConnectorConfigurations.AddRange(connectors.Select(name =>
            new ConnectorConfigurationEntity { Id = Guid.CreateVersion7(), ConnectorName = name }));
        await db.SaveChangesAsync();
        return tenant;
    }

    [Fact]
    public async Task ARecordIsKeptWithAllItSays_UntilItIsRead()
    {
        var repository = Repository(await SeedAsync("glooko"));
        var program = new UnreadRecord(UnreadRecordKind.BasalProgram, "program", null)
        {
            Name = "Day\0", KeepsEarlierVersion = true, IsActive = true,
        };

        (await repository.ApplyAsync("Glooko", [Dose("a"), program], [])).Should().BeTrue();

        var standing = await repository.GetAsync("Glooko");
        standing.Select(r => r.Record).Should().BeEquivalentTo([Dose("a"), program with { Name = "Day\uFFFD" }]);
        standing.Should().OnlyContain(r => r.ConnectorName == "glooko"
            && r.FirstLeftOutAt == Start.UtcDateTime && r.AnnouncedAt == null && r.DismissedAt == null);

        await repository.ApplyAsync("glooko", [], ["a"]);
        (await repository.GetAsync("glooko")).Should().ContainSingle().Which.Record.Key.Should().Be("program");
    }

    [Fact]
    public async Task ARecordLeftOutAgainStaysAnnouncedAndDismissed()
    {
        var repository = Repository(await SeedAsync("glooko"));
        await repository.ApplyAsync("glooko", [Dose("a")], []);
        await repository.MarkAnnouncedAsync([(await repository.GetAsync("glooko")).Single().Id]);
        await repository.DismissAsync("glooko", Start.UtcDateTime);
        _clock.Advance(TimeSpan.FromMinutes(5));

        await repository.ApplyAsync("glooko", [Dose("a", minute: 1)], []);

        var record = (await repository.GetAsync("glooko")).Should().ContainSingle().Subject;
        record.Record.At.Should().Be(Start.UtcDateTime.AddMinutes(1));
        record.FirstLeftOutAt.Should().Be(Start.UtcDateTime);
        record.AnnouncedAt.Should().NotBeNull();
        record.DismissedAt.Should().NotBeNull();
        (await repository.GetShownAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ARecordWhoseKindChangedIsNew()
    {
        var repository = Repository(await SeedAsync("nightscout"));
        await repository.ApplyAsync("nightscout", [Dose("a") with { Kind = UnreadRecordKind.Record }], []);
        await repository.MarkAnnouncedAsync([(await repository.GetAsync("nightscout")).Single().Id]);
        await repository.DismissAsync("nightscout", Start.UtcDateTime);
        _clock.Advance(TimeSpan.FromMinutes(5));

        await repository.ApplyAsync("nightscout", [Dose("a")], []);

        var record = (await repository.GetShownAsync()).Should().ContainSingle().Subject;
        record.AnnouncedAt.Should().BeNull();
        record.FirstLeftOutAt.Should().Be(Start.UtcDateTime.AddMinutes(5));
    }

    [Fact]
    public async Task ADismissalEndsOnlyWhatItsReaderSaw_OfThatConnector()
    {
        var repository = Repository(await SeedAsync("glooko", "nightscout"));
        await repository.ApplyAsync("glooko", [Dose("seen")], []);
        await repository.ApplyAsync("nightscout", [Dose("other")], []);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await repository.ApplyAsync("glooko", [Dose("seen"), Dose("later")], []);

        (await repository.DismissAsync("Glooko", Start.UtcDateTime)).Should().Be(1);

        (await repository.GetShownAsync()).Select(r => r.Record.Key).Should().BeEquivalentTo("later", "other");
    }

    [Fact]
    public async Task AConnectorWithNoConfigurationKeepsNothing()
    {
        var repository = Repository(await SeedAsync());

        (await repository.ApplyAsync("glooko", [Dose("a")], [])).Should().BeFalse();
    }

    [Fact]
    public async Task ARecordGoesWithTheConfigurationOfItsConnector()
    {
        var tenant = await SeedAsync("glooko");
        await Repository(tenant).ApplyAsync("glooko", [Dose("a")], []);

        await using (var db = Context(tenant))
        {
            db.ConnectorConfigurations.RemoveRange(await db.ConnectorConfigurations.ToListAsync());
            await db.SaveChangesAsync();
        }

        await using var after = Context(tenant);
        (await after.ConnectorUnreadRecords.IgnoreQueryFilters().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ATenantNeitherReadsNorChangesTheRecordsOfAnother()
    {
        var owner = await SeedAsync("glooko");
        var other = Repository(await SeedAsync("glooko"));
        await Repository(owner).ApplyAsync("glooko", [Dose("a")], []);

        (await other.GetAsync("glooko")).Should().BeEmpty();
        (await other.GetShownAsync()).Should().BeEmpty();
        await other.ApplyAsync("glooko", [], ["a"]);
        (await other.DismissAsync("glooko", DateTime.MaxValue.ToUniversalTime())).Should().Be(0);

        (await Repository(owner).GetShownAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task ThousandsOfRecordsAreKeptAndReadInOneRunEach()
    {
        var repository = Repository(await SeedAsync("nightscout"));
        UnreadRecord[] many = [.. Enumerable.Range(0, 5000).Select(i => Dose($"r{i}", i))];

        await repository.ApplyAsync("nightscout", many, []);
        (await repository.GetAsync("nightscout")).Should().HaveCount(5000);
        await repository.ApplyAsync("nightscout", [], [.. many.Select(r => r.Key)]);

        (await repository.GetAsync("nightscout")).Should().BeEmpty();
    }
}
