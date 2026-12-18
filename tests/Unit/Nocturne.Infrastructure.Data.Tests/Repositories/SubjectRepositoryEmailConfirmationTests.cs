using Microsoft.EntityFrameworkCore;
using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// Whether a stored address counts as confirmed: set only by a confirmation, cleared by every
/// write that changes the address.
/// </summary>
public class SubjectRepositoryEmailConfirmationTests : IDisposable
{
    private static readonly DateTime First = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Later = First.AddDays(3);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public SubjectRepositoryEmailConfirmationTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant);
    }

    public void Dispose() => _db.Dispose();

    private SubjectRepository Subjects() =>
        new(new TestNocturneDbContextFactory(_db.CreateContext(_tenant)), AccountLinkRoutes.Off, time: TimeProvider.System);

    private async Task<Guid> ConfirmedSubjectAsync(string email = "a@example.test")
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person", Email: email), CancellationToken.None);
        (await Subjects().ConfirmEmailAsync(id, email, First, CancellationToken.None))
            .Should().BeOfType<EmailConfirmation.Confirmed>();
        return id;
    }

    private async Task<SubjectRecord> GetAsync(Guid id) => (await Subjects().GetAsync(id, CancellationToken.None))!;

    [Fact]
    public async Task FindByConfirmedEmailAsync_FindsTheConfirmedAddressInAnyCaseAndSpacing()
    {
        var id = await ConfirmedSubjectAsync("Member@Example.test");

        var found = await Subjects().FindByConfirmedEmailAsync(" member@example.TEST ", CancellationToken.None);

        found.Select(s => s.Id).Should().Equal(id);
    }

    [Fact]
    public async Task FindByConfirmedEmailAsync_SkipsAnUnconfirmedAddressAnInactiveAccountAndASystemSubject()
    {
        await Subjects().CreateAsync(new NewSubject("Unconfirmed", Email: "same@example.test"), CancellationToken.None);
        var inactive = await ConfirmedSubjectAsync("same@example.test");
        await Subjects().UpdateAsync(inactive, new SubjectEdit(IsActive: false), CancellationToken.None);
        await Subjects().CreateAsync(
            new NewSubject("System", Email: "same@example.test", IsSystemSubject: true, EmailConfirmedAt: First),
            CancellationToken.None);

        (await Subjects().FindByConfirmedEmailAsync("same@example.test", CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateAsync_WithADifferentAddress_ClearsTheConfirmation()
    {
        var id = await ConfirmedSubjectAsync();

        await Subjects().UpdateAsync(id, new SubjectEdit(Email: "b@example.test"), CancellationToken.None);

        var record = await GetAsync(id);
        record.Email.Should().Be("b@example.test");
        record.EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task UpdateAsync_WithTheSameAddressInAnotherCase_KeepsTheConfirmation()
    {
        var id = await ConfirmedSubjectAsync();

        await Subjects().UpdateAsync(id, new SubjectEdit(Email: " A@Example.TEST "), CancellationToken.None);

        (await GetAsync(id)).EmailConfirmedAt.Should().Be(First);
    }

    [Fact]
    public async Task UpdateAsync_WithoutAnAddress_LeavesTheConfirmation()
    {
        var id = await ConfirmedSubjectAsync();

        await Subjects().UpdateAsync(id, new SubjectEdit(Name: "Renamed"), CancellationToken.None);

        (await GetAsync(id)).EmailConfirmedAt.Should().Be(First);
    }

    [Fact]
    public async Task UpdateProfileAsync_WithADifferentAddress_ClearsTheConfirmation()
    {
        var id = await ConfirmedSubjectAsync();

        await Subjects().UpdateProfileAsync(id, new SubjectProfile("Person", "b@example.test", null), CancellationToken.None);

        (await GetAsync(id)).EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task UpdateProfileAsync_WithTheSameAddressInAnotherCase_KeepsTheConfirmation()
    {
        var id = await ConfirmedSubjectAsync();

        await Subjects().UpdateProfileAsync(id, new SubjectProfile("Person", "A@EXAMPLE.test", null), CancellationToken.None);

        (await GetAsync(id)).EmailConfirmedAt.Should().Be(First);
    }

    [Fact]
    public async Task UpdateProfileAsync_WithNoAddress_ClearsTheConfirmation()
    {
        var id = await ConfirmedSubjectAsync();

        await Subjects().UpdateProfileAsync(id, new SubjectProfile("Person", null, null), CancellationToken.None);

        var record = await GetAsync(id);
        record.Email.Should().BeNull();
        record.EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public void SetEmail_OnTheEntity_FollowsTheSameRule()
    {
        var entity = new SubjectEntity();
        entity.SetEmail("a@example.test");
        entity.ConfirmEmail("a@example.test", First).Should().BeTrue();

        entity.SetEmail("A@example.test");
        entity.EmailConfirmedAt.Should().Be(First);

        entity.SetEmail("b@example.test");
        entity.EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task ConfirmEmailAsync_ForTheAddressOnTheAccount_Confirms()
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person", Email: "a@example.test"), CancellationToken.None);
        (await GetAsync(id)).EmailConfirmedAt.Should().BeNull();

        var result = await Subjects().ConfirmEmailAsync(id, "A@example.test ", First, CancellationToken.None);

        result.Should().Be(new EmailConfirmation.Confirmed(First, JustNow: true));
        (await GetAsync(id)).EmailConfirmedAt.Should().Be(First);
    }

    [Fact]
    public async Task ConfirmEmailAsync_ForAnotherAddress_ConfirmsNothing()
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person", Email: "a@example.test"), CancellationToken.None);

        var result = await Subjects().ConfirmEmailAsync(id, "b@example.test", First, CancellationToken.None);

        result.Should().BeOfType<EmailConfirmation.AddressMismatch>();
        (await GetAsync(id)).EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task ConfirmEmailAsync_ForAnAccountWithNoAddress_ConfirmsNothing()
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person"), CancellationToken.None);

        var result = await Subjects().ConfirmEmailAsync(id, "a@example.test", First, CancellationToken.None);

        result.Should().BeOfType<EmailConfirmation.AddressMismatch>();
        (await GetAsync(id)).EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task ConfirmEmailAsync_ForAnUnknownSubject_ReportsNotFound()
    {
        var result = await Subjects().ConfirmEmailAsync(Guid.CreateVersion7(), "a@example.test", First, CancellationToken.None);

        result.Should().BeOfType<EmailConfirmation.NotFound>();
    }

    [Fact]
    public async Task ConfirmEmailAsync_ForAnAddressAlreadyConfirmed_KeepsTheFirstTime()
    {
        var id = await ConfirmedSubjectAsync();

        var result = await Subjects().ConfirmEmailAsync(id, "a@example.test", Later, CancellationToken.None);

        result.Should().Be(new EmailConfirmation.Confirmed(First));
        (await GetAsync(id)).EmailConfirmedAt.Should().Be(First);
    }

    [Fact]
    public async Task ConfirmEmailAsync_WithAProofForTheAddressTheAccountHasLeft_ConfirmsNothing()
    {
        var id = await ConfirmedSubjectAsync();
        await Subjects().UpdateAsync(id, new SubjectEdit(Email: "b@example.test"), CancellationToken.None);

        var result = await Subjects().ConfirmEmailAsync(id, "a@example.test", Later, CancellationToken.None);

        result.Should().BeOfType<EmailConfirmation.AddressMismatch>();
        (await GetAsync(id)).EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task CreateAsync_WithoutAConfirmationTime_StoresTheAddressUnconfirmed()
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person", Email: "a@example.test"), CancellationToken.None);

        (await GetAsync(id)).EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task CreateAsync_WithAConfirmationTime_StoresTheAddressConfirmed()
    {
        var id = await Subjects().CreateAsync(
            new NewSubject("Person", Email: "a@example.test", EmailConfirmedAt: First), CancellationToken.None);

        (await GetAsync(id)).EmailConfirmedAt.Should().Be(First);
    }

    [Fact]
    public async Task CreateAsync_WithAConfirmationTimeButNoAddress_ConfirmsNothing()
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person", EmailConfirmedAt: First), CancellationToken.None);

        (await GetAsync(id)).EmailConfirmedAt.Should().BeNull();
    }

    private async Task<DbUnitOfWork> OpenUnitAsync() =>
        await DbUnitOfWork.OpenAsync(new TestNocturneDbContextFactory(_db.CreateContext(_tenant)));

    [Theory]
    [InlineData("a@example.test", "a@example.test", true)]
    [InlineData("a@example.test", "A@EXAMPLE.TEST", true)]
    [InlineData(" a@example.test ", "a@example.test", true)]
    [InlineData("a@example.test", "  a@example.test", true)]
    [InlineData("a@example.test", "b@example.test", false)]
    [InlineData("a@example.test", "a@example.test.au", false)]
    [InlineData(null, "a@example.test", false)]
    public async Task ConfirmEmailAsync_ConfirmsOnlyTheSameAddress(string? stored, string named, bool matches)
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person", Email: stored), CancellationToken.None);

        var result = await Subjects().ConfirmEmailAsync(id, named, First, CancellationToken.None);

        (result is EmailConfirmation.Confirmed).Should().Be(matches);
        (await GetAsync(id)).EmailConfirmedAt.Should().Be(matches ? First : null);
    }

    [Theory]
    [InlineData("kate@example.test", "Kate@example.test")]
    [InlineData("Kate@example.test", "kate@example.test")]
    public async Task ConfirmEmailAsync_ForAnAddressThatOnlyFoldsToTheStoredOne_ConfirmsNothing(string stored, string named)
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person", Email: stored), CancellationToken.None);

        var result = await Subjects().ConfirmEmailAsync(id, named, First, CancellationToken.None);

        result.Should().BeOfType<EmailConfirmation.AddressMismatch>();
        (await GetAsync(id)).EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task ConfirmEmailAsync_InAUnitOfWork_RefreshesTheCopyTheUnitHolds()
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person", Email: "a@example.test"), CancellationToken.None);
        await using var unit = await OpenUnitAsync();
        var inUnit = new SubjectRepository(unit, AccountLinkRoutes.Off, time: TimeProvider.System);
        await inUnit.UpdateAsync(id, new SubjectEdit(Name: "Renamed"), CancellationToken.None);

        await inUnit.ConfirmEmailAsync(id, "a@example.test", First, CancellationToken.None);
        unit.Context.Subjects.Local.Single().EmailConfirmedAt.Should().Be(First);
        unit.Context.ChangeTracker.Entries<SubjectEntity>().Single().Property(s => s.EmailConfirmedAt)
            .IsModified.Should().BeFalse();
        await unit.Context.SaveChangesAsync();

        var record = await GetAsync(id);
        record.Name.Should().Be("Renamed");
        record.EmailConfirmedAt.Should().Be(First);
    }

    [Fact]
    public async Task AnAddressChangeStagedBeforeAConfirmationCommits_EndsWithTheNewAddressUnconfirmed()
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person", Email: "a@example.test"), CancellationToken.None);
        await using var admin = await OpenUnitAsync();
        await new SubjectRepository(admin, AccountLinkRoutes.Off, time: TimeProvider.System).UpdateProfileAsync(
            id, new SubjectProfile("Person", "z@example.test", null), CancellationToken.None);

        (await Subjects().ConfirmEmailAsync(id, "a@example.test", First, CancellationToken.None))
            .Should().BeOfType<EmailConfirmation.Confirmed>();
        await admin.Context.SaveChangesAsync();

        var record = await GetAsync(id);
        record.Email.Should().Be("z@example.test");
        record.EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task AConfirmationForTheOldAddressAfterTheChangeCommits_IsRefused()
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person", Email: "a@example.test"), CancellationToken.None);
        await Subjects().UpdateProfileAsync(id, new SubjectProfile("Person", "z@example.test", null), CancellationToken.None);

        (await Subjects().ConfirmEmailAsync(id, "a@example.test", First, CancellationToken.None))
            .Should().BeOfType<EmailConfirmation.AddressMismatch>();

        (await GetAsync(id)).EmailConfirmedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOperatorSetRacingAnAdministratorsChange_EndsAsAConsistentPair(bool adminSavesLast)
    {
        var id = await Subjects().CreateAsync(new NewSubject("Person", Email: "a@example.test"), CancellationToken.None);
        await using var admin = await OpenUnitAsync();
        await new SubjectRepository(admin, AccountLinkRoutes.Off, time: TimeProvider.System).UpdateProfileAsync(
            id, new SubjectProfile("Person", "m@example.test", null), CancellationToken.None);
        if (!adminSavesLast)
            await admin.Context.SaveChangesAsync();

        (await Subjects().SetConfirmedEmailAsync(id, "v@example.test", Later, EmailReplacement.Any, CancellationToken.None))
            .Should().BeOfType<EmailConfirmation.Confirmed>();
        if (adminSavesLast)
            await admin.Context.SaveChangesAsync();

        var record = await GetAsync(id);
        if (adminSavesLast)
        {
            record.Email.Should().Be("m@example.test");
            record.EmailConfirmedAt.Should().BeNull();
        }
        else
        {
            record.Email.Should().Be("v@example.test");
            record.EmailConfirmedAt.Should().Be(Later);
        }
    }

    private async Task<Guid> SubjectAsync(string? email, DateTime? confirmedAt = null) =>
        await Subjects().CreateAsync(new NewSubject("Person", Email: email, EmailConfirmedAt: confirmedAt), CancellationToken.None);

    [Theory]
    [InlineData(null, false, EmailReplacement.None, false)]
    [InlineData(null, false, EmailReplacement.Empty, true)]
    [InlineData(null, false, EmailReplacement.Any, true)]
    [InlineData("a@example.test", false, EmailReplacement.None, false)]
    [InlineData("a@example.test", false, EmailReplacement.Empty, false)]
    [InlineData("a@example.test", false, EmailReplacement.Any, true)]
    [InlineData("a@example.test", true, EmailReplacement.None, false)]
    [InlineData("a@example.test", true, EmailReplacement.Empty, false)]
    [InlineData("a@example.test", true, EmailReplacement.Any, true)]
    public async Task SetConfirmedEmailAsync_PutsADifferentAddressInPlaceOnlyAsFarAsItMay(
        string? stored, bool storedConfirmed, EmailReplacement replace, bool written)
    {
        var id = await SubjectAsync(stored, storedConfirmed ? First : null);

        var result = await Subjects().SetConfirmedEmailAsync(id, " b@example.test ", Later, replace, CancellationToken.None);

        var record = await GetAsync(id);
        if (written)
        {
            result.Should().Be(new EmailConfirmation.Confirmed(Later, JustNow: true, ReplacedConfirmed: storedConfirmed));
            record.Email.Should().Be("b@example.test");
            record.EmailConfirmedAt.Should().Be(Later);
        }
        else
        {
            result.Should().BeOfType<EmailConfirmation.AddressMismatch>();
            record.Email.Should().Be(stored);
            record.EmailConfirmedAt.Should().Be(storedConfirmed ? First : null);
        }
    }

    [Theory]
    [InlineData(EmailReplacement.None)]
    [InlineData(EmailReplacement.Empty)]
    [InlineData(EmailReplacement.Any)]
    public async Task SetConfirmedEmailAsync_OfTheAddressHeld_KeepsItsSpellingAndConfirmsIt(EmailReplacement replace)
    {
        var id = await SubjectAsync("a@Example.test");

        var result = await Subjects().SetConfirmedEmailAsync(id, "a@example.TEST", Later, replace, CancellationToken.None);

        result.Should().Be(new EmailConfirmation.Confirmed(Later, JustNow: true));
        var record = await GetAsync(id);
        record.Email.Should().Be("a@Example.test");
        record.EmailConfirmedAt.Should().Be(Later);
    }

    [Fact]
    public async Task SetConfirmedEmailAsync_OnARemoteAccount_StoresNothing()
    {
        var remote = SubjectEntity.NewRemote(Guid.CreateVersion7(), "remote");
        await using (var db = _db.CreateContext())
        {
            db.Subjects.Add(remote);
            await db.SaveChangesAsync();
        }

        (await Subjects().SetConfirmedEmailAsync(remote.Id, "a@example.test", Later, EmailReplacement.Any, CancellationToken.None))
            .Should().BeOfType<EmailConfirmation.RemoteAccount>();
        (await GetAsync(remote.Id)).Email.Should().BeNull();
    }

    private SubjectRepository SubjectsWith(BeforeStatement hook) => new(
        TestDbContextFactory.ForOptions(
            new DbContextOptionsBuilder<NocturneDbContext>(_db.Options).AddInterceptors(hook).Options, _tenant),
        AccountLinkRoutes.Off, time: TimeProvider.System);

    /// <summary>Commits the pair <paramref name="next"/> names for the n-th time it runs, through a context of its own.</summary>
    private Func<Task> Commits(Guid id, Func<int, (string Email, DateTime? ConfirmedAt)> next)
    {
        var n = 0;
        return async () =>
        {
            var (email, confirmedAt) = next(++n);
            await using var db = _db.CreateContext();
            await db.Subjects.Where(s => s.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Email, email)
                .SetProperty(x => x.EmailConfirmedAt, confirmedAt));
        };
    }

    [Fact]
    public async Task AnAddressConfirmedBetweenTheReadAndTheWrite_IsNotReplacedByAFill()
    {
        var id = await SubjectAsync(null);
        var hook = new BeforeStatement(
            BeforeStatement.UpdateOf("subjects"), 1, Commits(id, _ => ("chosen@example.test", First)));

        var result = await SubjectsWith(hook).SetConfirmedEmailAsync(
            id, "provider@example.test", Later, EmailReplacement.Empty, CancellationToken.None);

        hook.Fired.Should().Be(1);
        result.Should().BeOfType<EmailConfirmation.AddressMismatch>();
        var record = await GetAsync(id);
        record.Email.Should().Be("chosen@example.test");
        record.EmailConfirmedAt.Should().Be(First);
    }

    [Fact]
    public async Task AChangeBetweenTheReadAndTheWrite_IsReadAgainBeforeItIsReplaced()
    {
        var id = await SubjectAsync("a@example.test");
        var hook = new BeforeStatement(
            BeforeStatement.UpdateOf("subjects"), 1, Commits(id, _ => ("x@example.test", First)));

        var result = await SubjectsWith(hook).SetConfirmedEmailAsync(
            id, "new@example.test", Later, EmailReplacement.Any, CancellationToken.None);

        result.Should().Be(new EmailConfirmation.Confirmed(Later, JustNow: true, ReplacedConfirmed: true));
        (await GetAsync(id)).Email.Should().Be("new@example.test");
    }

    [Fact]
    public async Task AnAddressThatChangesUnderEveryAttempt_IsContendedAndKeepsTheLastChange()
    {
        var id = await SubjectAsync("a@example.test");
        var hook = new BeforeStatement(
            BeforeStatement.UpdateOf("subjects"), 3, Commits(id, n => ($"x{n}@example.test", null)));

        var result = await SubjectsWith(hook).SetConfirmedEmailAsync(
            id, "new@example.test", Later, EmailReplacement.Any, CancellationToken.None);

        result.Should().BeOfType<EmailConfirmation.Contended>();
        hook.Fired.Should().Be(2);
        var record = await GetAsync(id);
        record.Email.Should().Be("x2@example.test");
        record.EmailConfirmedAt.Should().BeNull();
    }

    [Fact]
    public async Task SetConfirmedEmailAsync_InAUnitOfWork_RefreshesThePairTheUnitHolds()
    {
        var id = await SubjectAsync("a@example.test", First);
        await using var unit = await OpenUnitAsync();
        var inUnit = new SubjectRepository(unit, AccountLinkRoutes.Off, time: TimeProvider.System);
        await inUnit.UpdateAsync(id, new SubjectEdit(Name: "Renamed"), CancellationToken.None);

        await inUnit.SetConfirmedEmailAsync(id, "b@example.test", Later, EmailReplacement.Any, CancellationToken.None);
        await unit.Context.SaveChangesAsync();

        var record = await GetAsync(id);
        record.Name.Should().Be("Renamed");
        record.Email.Should().Be("b@example.test");
        record.EmailConfirmedAt.Should().Be(Later);
    }
}
