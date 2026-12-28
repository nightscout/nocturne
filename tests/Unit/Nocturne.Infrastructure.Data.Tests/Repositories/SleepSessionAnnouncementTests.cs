using Nocturne.Core.Contracts.Audit;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// Each write over one app's sleep sessions announces the session type once its change is committed,
/// and one that matches no session announces nothing: the announcement is what evaluates the rules that
/// read sleep at once.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class SleepSessionAnnouncementTests : IDisposable
{
    private const string App = "Google Health";
    private const string OtherApp = "Google Fit";

    private static readonly DateTime End = new(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc);

    private const string Connector = "nightscout-connector";

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;
    private readonly Guid _session;

    public SleepSessionAnnouncementTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant, "a");
        _session = Guid.CreateVersion7();
        using var db = _db.CreateContext();
        db.SleepSessions.Add(new SleepSessionEntity
        {
            Id = _session,
            TenantId = _tenant,
            StartTime = End.AddHours(-8),
            EndTime = End,
            Source = SleepSource.Google.ToString(),
            SourceApp = App,
            OriginalId = "night-1",
            DataSource = Connector,
        });
        db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    public static TheoryData<string, bool> Writes => new()
    {
        { "purge", true }, { "retire", true }, { "delete", true }, { "delete connector", true },
        { "purge", false }, { "retire", false }, { "delete", false }, { "delete connector", false },
    };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AWriteAnnouncesSessionsOnceCommittedAndOnlyWhenItMatchedOne(string write, bool matches)
    {
        var app = matches ? App : OtherApp;
        var changes = new ReadAtPublishRecordChanges<int>(LiveSessions);
        var repository = new SleepSessionRepository(_db.ContextFactory.AsNocturneFactory(), changes: changes, time: TimeProvider.System);

        var written = write switch
        {
            "purge" => await repository.PurgeSourceAppAsync(SleepSource.Google, app),
            "retire" => await repository.RetireAsync(SleepSource.Google, app, [_session], End),
            "delete" => await repository.DeleteSourceAppAsync(
                SleepSource.Google, app, new TestAuditActor(), "data_source=google-health-connector"),
            "delete connector" => await repository.DeleteDataSourceAsync(
                matches ? Connector : "other-connector", new TestAuditActor(), $"data_source={Connector}"),
            _ => throw new ArgumentOutOfRangeException(nameof(write)),
        };

        written.Should().Be(matches ? 1 : 0);
        changes.ReadsAtEachPublishOf(typeof(SleepSession)).Should().Equal(matches ? new[] { 0 } : []);
    }

    private async Task<int> LiveSessions()
    {
        await using var db = _db.CreateContext();
        return await db.SleepSessions.CountAsync();
    }
}
