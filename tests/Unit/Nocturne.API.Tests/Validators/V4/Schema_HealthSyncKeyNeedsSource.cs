// Target project: tests/Unit/Nocturne.API.Tests (folder Validators/V4)
using FluentAssertions;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.V4;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

/// <summary>A sync key is the pair; without the source the unique index compares a NULL and a resend is stored again.</summary>
[Trait("Category", "Unit")]
public class Schema_HealthSyncKeyNeedsSource
{
    [Fact]
    public void A_drink_with_a_sync_identifier_needs_a_data_source() =>
        new UpsertFluidIntakeRequestValidator()
            .Validate(new UpsertFluidIntakeRequest { Timestamp = DateTimeOffset.UtcNow, VolumeMl = 250m, SyncIdentifier = "drink-1" })
            .Errors.Should().Contain(e => e.ErrorMessage == RecordColumnRules.DataSourceRequiredMessage);

    [Fact]
    public void A_step_count_with_a_sync_identifier_needs_a_data_source() =>
        new UpsertStepCountRequestValidator()
            .Validate(new UpsertStepCountRequest { Timestamp = DateTimeOffset.UtcNow, Metric = 500, SyncIdentifier = "steps-1" })
            .Errors.Should().Contain(e => e.ErrorMessage == RecordColumnRules.DataSourceRequiredMessage);

    [Fact]
    public void A_heart_rate_with_a_sync_identifier_needs_a_data_source() =>
        new UpsertHeartRateRequestValidator()
            .Validate(new UpsertHeartRateRequest { Timestamp = DateTimeOffset.UtcNow, Bpm = 70, SyncIdentifier = "hr-1" })
            .Errors.Should().Contain(e => e.ErrorMessage == RecordColumnRules.DataSourceRequiredMessage);
}
