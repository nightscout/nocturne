using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Interceptors;

/// <summary>
/// The mutation audit of the patient record: who changed which field and when, with the values of the time
/// zone and the carb absorption rate only.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PatientRecordAuditTests : IDisposable
{
    private const string Redacted = "[redacted]";

    private static readonly Guid TenantId = Guid.CreateVersion7();
    private static readonly string[] Shown = [nameof(PatientRecordEntity.Timezone), nameof(PatientRecordEntity.CarbAbsorptionRate)];

    private readonly SqliteTestDatabase _db =
        TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", new MutationAuditInterceptor());

    private readonly TestAuditActor _caregiver = new() { SubjectId = Guid.CreateVersion7(), SubjectName = "Caregiver", AuthType = "Session" };

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task A_changed_birth_date_records_who_and_when_and_not_the_dates()
    {
        await UpdateAsync(r => r.DateOfBirth = new DateOnly(1980, 2, 3));
        var before = DateTime.UtcNow.AddSeconds(-1);

        await UpdateAsync(r => r.DateOfBirth = new DateOnly(1990, 4, 5));

        var row = (await RowsAsync()).Last();
        row.EntityType.Should().Be("PatientRecord");
        row.EntityId.Should().Be((await RecordAsync()).Id);
        row.Action.Should().Be("update");
        row.ActorSubjectId.Should().Be(_caregiver.SubjectId);
        row.ActorName.Should().Be("Caregiver");
        row.CreatedAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTime.UtcNow.AddSeconds(1));
        Changes(row).Should().BeEquivalentTo(new Dictionary<string, (string?, string?)>
        {
            [nameof(PatientRecordEntity.DateOfBirth)] = (Redacted, Redacted),
        });
        row.ChangesJson.Should().NotContain("1980").And.NotContain("1990");
    }

    [Fact]
    public async Task A_changed_time_zone_and_carb_absorption_rate_record_both_values()
    {
        await UpdateAsync(r => r.Timezone = "Europe/Stockholm");
        await UpdateAsync(r => r.Timezone = "Australia/Sydney");
        await Repository().SetCarbAbsorptionRateAsync(30);
        await Repository().SetCarbAbsorptionRateAsync(45);

        var rows = await RowsAsync();

        rows.Where(r => r.Action == "update").Select(r => Changes(r).Should().ContainSingle().Subject).Should().Equal(
            new(nameof(PatientRecordEntity.Timezone), (null, "Europe/Stockholm")),
            new(nameof(PatientRecordEntity.Timezone), ("Europe/Stockholm", "Australia/Sydney")),
            new(nameof(PatientRecordEntity.CarbAbsorptionRate), (null, "30")),
            new(nameof(PatientRecordEntity.CarbAbsorptionRate), ("30", "45")));
    }

    [Fact]
    public async Task Every_other_field_is_recorded_as_changed_without_its_value()
    {
        await Repository().GetOrCreateAsync();
        await UpdateAsync(r =>
        {
            r.DiabetesType = DiabetesType.Other;
            r.DiabetesTypeOther = "private-type";
            r.DiagnosisDate = new DateOnly(2001, 1, 1);
            r.DateOfBirth = new DateOnly(1980, 1, 1);
            r.Sex = BiologicalSex.Female;
            r.PreferredName = "private-name";
            r.Pronouns = "private-pronouns";
            r.AvatarUrl = "https://images.example/private.png";
        });
        await Repository().SetTakesNoInsulinAsync(true);
        await Repository().SetTargetGroupAsync(DiabetesPopulation.Pregnancy);

        var changed = (await RowsAsync()).Where(r => r.Action == "update").SelectMany(Changes).ToList();

        changed.Select(c => c.Key).Should().BeEquivalentTo(FieldNames().Except(Shown), "each field of the record is written once here");
        changed.Should().OnlyContain(c => c.Value.Old == Redacted && c.Value.New == Redacted);
    }

    /// <summary>A field added to the record is hidden until somebody decides here that its value may show.</summary>
    [Fact]
    public void Only_the_time_zone_and_the_carb_absorption_rate_show_their_values()
    {
        FieldNames()
            .Where(name => !typeof(PatientRecordEntity).GetProperty(name)!.IsDefined(typeof(AuditRedactedAttribute)))
            .Should().BeEquivalentTo(Shown);
    }

    [Fact]
    public async Task The_first_record_is_recorded_as_created_with_no_fields()
    {
        await Repository().SetTargetGroupAsync(DiabetesPopulation.Pregnancy);

        var row = (await RowsAsync()).Should().ContainSingle().Subject;
        row.Action.Should().Be("create");
        row.ActorSubjectId.Should().Be(_caregiver.SubjectId);
        row.ChangesJson.Should().BeNull();
    }

    [Fact]
    public async Task A_save_that_changes_nothing_and_a_change_by_the_system_record_nothing()
    {
        await UpdateAsync(r => r.DateOfBirth = new DateOnly(1980, 1, 1));
        var recorded = (await RowsAsync()).Count;
        recorded.Should().Be(2);

        await UpdateAsync(_ => { });
        await Repository(new SystemAuditContext()).SetTakesNoInsulinAsync(true);

        (await RecordAsync()).TakesNoInsulin.Should().BeTrue();
        (await RowsAsync()).Should().HaveCount(recorded);
    }

    private PatientRecordRepository Repository(IAuditContext? actor = null) =>
        new(new SuppliedContextFactory(() => _db.CreateContext().ActingAs(actor ?? _caregiver)), NullLogger<PatientRecordRepository>.Instance);

    private async Task UpdateAsync(Action<PatientRecord> change)
    {
        var record = await Repository().GetOrCreateAsync();
        change(record);
        await Repository().UpdateAsync(record, WriteOrigin.Live);
    }

    private async Task<PatientRecordEntity> RecordAsync()
    {
        await using var db = _db.CreateContext();
        return await db.PatientRecords.AsNoTracking().SingleAsync();
    }

    private async Task<List<MutationAuditLogEntity>> RowsAsync()
    {
        await using var db = _db.CreateContext();
        return [.. (await db.MutationAuditLog.AsNoTracking().ToListAsync()).OrderBy(r => r.CreatedAt)];
    }

    /// <summary>The mapped fields a person can change: neither the key, the tenant nor bookkeeping.</summary>
    private IEnumerable<string> FieldNames()
    {
        using var db = _db.CreateContext();
        return [.. db.Model.FindEntityType(typeof(PatientRecordEntity))!.GetProperties()
            .Where(p => !p.IsPrimaryKey() && p.PropertyInfo is { } property
                        && p.Name != nameof(ITenantScoped.TenantId)
                        && !property.IsDefined(typeof(AuditIgnoredAttribute)))
            .Select(p => p.Name)];
    }

    private static Dictionary<string, (string? Old, string? New)> Changes(MutationAuditLogEntity row) =>
        JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(row.ChangesJson!)!
            .ToDictionary(c => c.Key, c => (Text(c.Value["old"]), Text(c.Value["new"])));

    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.ToString();
}
