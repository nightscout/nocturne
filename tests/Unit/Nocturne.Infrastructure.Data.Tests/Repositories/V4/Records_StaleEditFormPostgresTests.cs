// Target project: tests/Unit/Nocturne.Infrastructure.Data.Tests (put in Repositories/V4/)
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// Demonstrates, at the repository, what a v4 PUT from a form opened before the source corrected the dose does. The
/// person changes the time only. The fix may belong in the controller, and the test then moves there.
/// </summary>
[Trait("Category", "Integration")]
public class Records_StaleEditFormPostgresTests(Records_StaleEditFormPostgresTests.Database database)
    : IClassFixture<Records_StaleEditFormPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("stale_edit_form");

    private BolusRepository Repository(Guid tenant, IAuditContext actor) => new(
        new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant, [], _ => { })),
        Mock.Of<IDuplicateLinker>(), actor, NullLogger<BolusRepository>.Instance);

    private static Bolus Sent(double insulin) => new()
    {
        Timestamp = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc),
        DataSource = DataSources.GlookoConnector, SyncIdentifier = "sync-1", LegacyId = "legacy-1", Insulin = insulin,
    };

    [Fact]
    public async Task A_form_opened_before_a_correction_does_not_write_the_old_dose_back()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"form-{tenant:N}", "stale-edit-form-test");
        }

        var source = Repository(tenant, new TestAuditActor { IsSystem = true });
        var person = Repository(tenant, new TestAuditActor { SubjectId = Guid.NewGuid(), AuthType = nameof(AuthType.SessionCookie) });

        var stored = await source.CreateAsync(Sent(5), WriteOrigin.Live);
        var form = (await person.GetByIdAsync(stored.Id))!;
        await source.BulkCreateAsync([Sent(3.2)], WriteOrigin.Live);
        (await person.GetByIdAsync(stored.Id))!.Insulin.Should().Be(3.2, "the source corrected the dose");

        form.Timestamp = form.Timestamp.AddMinutes(5);
        await person.UpdateAsync(stored.Id, form, WriteOrigin.Live);
        await source.BulkCreateAsync([Sent(3.2)], WriteOrigin.Live);

        var row = (await person.GetByIdAsync(stored.Id))!;
        row.Insulin.Should().Be(3.2);
        (row.EditedFields ?? []).Should().NotContain("Insulin");
    }
}
