using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>When an edit that reads a record and writes it back whole starts again.</summary>
[Trait("Category", "Integration")]
public class RowsAsReadPostgresTests(RowsAsReadPostgresTests.Database database) : IClassFixture<RowsAsReadPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("rows_as_read");

    private readonly Guid _tenant = Guid.NewGuid();

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, _tenant, [], _ => { });

    private BolusRepository Boluses => new(
        new SuppliedContextFactory(Context), Mock.Of<IDuplicateLinker>(), new TestAuditActor { IsSystem = true }, NullLogger<BolusRepository>.Instance);

    private async Task<Guid> StoredAsync(double insulin = 5)
    {
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(_tenant, $"rows-{_tenant:N}", "rows-as-read-test");
        }

        return (await Boluses.CreateAsync(
            new Bolus { Timestamp = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc), Insulin = insulin }, WriteOrigin.Live)).Id;
    }

    /// <summary>Another writer, whose flow is not the edit's.</summary>
    private static Task AnotherWriterAsync(Func<Task> write)
    {
        using (ExecutionContext.SuppressFlow())
            return Task.Run(write);
    }

    private Task AnotherWriterAsync(Guid id, Action<Bolus> change) => AnotherWriterAsync(() => ChangeAsync(id, change));

    private async Task ChangeAsync(Guid id, Action<Bolus> change)
    {
        var bolus = (await Boluses.GetByIdAsync(id))!;
        change(bolus);
        await Boluses.UpdateAsync(id, bolus, WriteOrigin.Live);
    }

    [Fact]
    public async Task An_edit_of_a_record_changed_since_its_read_starts_again_from_the_change()
    {
        var id = await StoredAsync();
        var attempts = 0;

        await RowsAsRead.WritingOverAsync(async () =>
        {
            var bolus = (await Boluses.GetByIdAsync(id))!;
            if (attempts++ == 0)
                await AnotherWriterAsync(id, b => b.Insulin = 3);
            bolus.Duration = 30;
            return await Boluses.UpdateAsync(id, bolus, WriteOrigin.Live);
        });

        attempts.Should().Be(2);
        var stored = (await Boluses.GetByIdAsync(id))!;
        (stored.Insulin, stored.Duration).Should().Be((3, 30));
    }

    [Fact]
    public async Task An_edit_does_not_start_again_for_its_own_writes()
    {
        var id = await StoredAsync();
        var attempts = 0;

        await RowsAsRead.WritingOverAsync(async () =>
        {
            attempts++;
            await ChangeAsync(id, b => b.Insulin = 3);
            await ChangeAsync(id, b => b.Insulin = 2);
            return true;
        });

        attempts.Should().Be(1);
        (await Boluses.GetByIdAsync(id))!.Insulin.Should().Be(2);
    }

    /// <summary>The document was read without the record, so leaving it out does not say that it is to go.</summary>
    [Fact]
    public async Task An_edit_does_not_delete_a_record_added_since_it_began()
    {
        await StoredAsync();
        Guid? added = null;
        var attempts = 0;

        await RowsAsRead.WritingOverAsync(async () =>
        {
            attempts++;
            if (added is { } shown)
                return (await Boluses.GetByIdAsync(shown))!.Insulin;

            await AnotherWriterAsync(async () => added = (await Boluses.CreateAsync(
                new Bolus { Timestamp = new DateTime(2026, 12, 3, 13, 0, 0, DateTimeKind.Utc), Insulin = 1 }, WriteOrigin.Live)).Id);
            // Reading it now does not make it part of what was read for the document.
            await Boluses.GetByIdAsync(added!.Value);
            await using var db = Context();
            return await db.AuditedSoftDeleteAsync(db.Set<BolusEntity>().Where(b => b.Id == added), null, "test");
        });

        attempts.Should().Be(2);
        (await Boluses.GetByIdAsync(added!.Value)).Should().NotBeNull();
    }

    /// <summary>Another instance stamps with a clock of its own, and a batch stamps its later rows ahead.</summary>
    [Fact]
    public async Task A_record_stamped_ahead_of_the_clock_makes_an_edit_start_again_once()
    {
        var id = await StoredAsync();
        await using (var db = Context())
            await db.Set<BolusEntity>().Where(b => b.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.SysUpdatedAt, DateTime.UtcNow.AddMinutes(10)));
        var attempts = 0;

        await RowsAsRead.WritingOverAsync(async () =>
        {
            attempts++;
            await ChangeAsync(id, b => b.Insulin = 3);
            return true;
        });

        attempts.Should().Be(2);
        (await Boluses.GetByIdAsync(id))!.Insulin.Should().Be(3);
    }

    [Fact]
    public async Task An_edit_of_a_record_that_changes_without_a_pause_is_written_in_the_end()
    {
        var id = await StoredAsync();
        var attempts = 0;

        await RowsAsRead.WritingOverAsync(async () =>
        {
            var bolus = (await Boluses.GetByIdAsync(id))!;
            attempts++;
            await AnotherWriterAsync(id, b => b.Insulin += 1);
            bolus.Duration = 30;
            return await Boluses.UpdateAsync(id, bolus, WriteOrigin.Live);
        });

        attempts.Should().Be(6);
        (await Boluses.GetByIdAsync(id))!.Duration.Should().Be(30);
    }

    [Fact]
    public async Task A_write_apart_from_the_edit_is_not_refused_and_a_write_after_it_neither()
    {
        var id = await StoredAsync();
        var attempts = 0;

        await RowsAsRead.WritingOverAsync(async () =>
        {
            attempts++;
            await Boluses.GetByIdAsync(id);
            await AnotherWriterAsync(id, b => b.Insulin = 3);
            await RowsAsRead.ApartAsync(() => ChangeAsync(id, b => b.Duration = 30));
            return true;
        });
        await ChangeAsync(id, b => b.Delivered = 1);

        attempts.Should().Be(1);
        var stored = (await Boluses.GetByIdAsync(id))!;
        (stored.Insulin, stored.Duration, stored.Delivered).Should().Be((3, 30, 1));
    }
}
